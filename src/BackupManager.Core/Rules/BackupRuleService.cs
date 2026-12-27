using BackupManager.Core.Data;
using BackupManager.Core.Security;
using BackupManager.Core.Volumes;
using Cronos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Core.Rules;

/// <summary>User-submitted Backup_Rule. Roots are absolute paths that must lie under a known Volume.</summary>
public sealed record BackupRuleInput(
    string Name,
    IReadOnlyList<string> Roots,
    IReadOnlyList<string>? Includes = null,
    IReadOnlyList<string>? Excludes = null,
    string? Cron = null,
    bool WatchEnabled = false,
    bool CatchUp = false,
    EncryptionMode EncryptionMode = EncryptionMode.SseS3,
    string DestPrefix = "",
    bool? SkipVcs = null,
    bool? RespectIgnoreFiles = null);

/// <summary>Thrown when a Backup_Rule is rejected. <see cref="Field"/> names the offending field (e.g. "Cron", "Roots[1]").</summary>
public sealed class RuleValidationException(string field, string message)
    : Exception($"Invalid {field}: {message}")
{
    public string Field { get; } = field;
}

public interface IBackupRuleService
{
    /// <summary>Validates and persists a new rule. Throws <see cref="RuleValidationException"/> when invalid.</summary>
    Task<BackupRule> CreateAsync(BackupRuleInput input, CancellationToken ct = default);

    /// <summary>Validates and replaces an existing rule's settings and roots. Returns null when the rule does not exist.</summary>
    Task<BackupRule?> UpdateAsync(long id, BackupRuleInput input, CancellationToken ct = default);

    Task<BackupRule?> GetAsync(long id, CancellationToken ct = default);
    Task<IReadOnlyList<BackupRule>> ListAsync(CancellationToken ct = default);

    /// <summary>Deletes the rule row and its roots only. Never touches S3 (Requirement 4.5).</summary>
    Task<bool> DeleteAsync(long id, CancellationToken ct = default);
}

public static class BackupRuleServiceCollectionExtensions
{
    /// <summary>Requires the database, <see cref="IVolumeProvider"/>, and <see cref="IDatabaseWriter"/> to be registered.</summary>
    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddBackupRules(
        this Microsoft.Extensions.DependencyInjection.IServiceCollection services)
    {
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
            .TryAddSingleton<IBackupRuleService>(services, sp => new BackupRuleService(
                sp.GetRequiredService<IDbContextFactory<BackupDbContext>>(),
                sp.GetRequiredService<IDatabaseWriter>(),
                sp.GetRequiredService<IVolumeProvider>()));
        return services;
    }
}

public static class CronValidator
{
    /// <summary>Returns null when valid (null or blank means no schedule), otherwise a reason.</summary>
    public static string? Validate(string? cron)
    {
        if (string.IsNullOrWhiteSpace(cron)) return null;
        var fields = cron.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (fields is not (5 or 6)) return "expected 5 fields (or 6 with seconds)";
        return TryParse(cron, out _) ? null : "not a valid cron expression";
    }

    /// <summary>Parses a 5-field or 6-field (with seconds) expression. Returns false for blank or invalid input.</summary>
    public static bool TryParse(string? cron, out CronExpression? expression)
    {
        expression = null;
        if (string.IsNullOrWhiteSpace(cron)) return false;
        var fields = cron.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (fields is not (5 or 6)) return false;
        return CronExpression.TryParse(cron, fields == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard, out expression);
    }
}

public sealed class BackupRuleService(
    IDbContextFactory<BackupDbContext> factory,
    IDatabaseWriter writer,
    IVolumeProvider volumes,
    TimeProvider? clock = null) : IBackupRuleService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<BackupRule> CreateAsync(BackupRuleInput input, CancellationToken ct = default)
    {
        var resolved = await ValidateAsync(input, ct);
        return await writer.WriteAsync(async (db, c) =>
        {
            await EnsureUniqueNameAsync(db, input.Name, null, c);
            var rule = new BackupRule();
            Apply(rule, input);
            rule.Roots = await ResolveRootsAsync(db, resolved, c);
            db.BackupRules.Add(rule);
            return rule;
        }, ct);
    }

    public async Task<BackupRule?> UpdateAsync(long id, BackupRuleInput input, CancellationToken ct = default)
    {
        var resolved = await ValidateAsync(input, ct);
        return await writer.WriteAsync<BackupRule?>(async (db, c) =>
        {
            var rule = await db.BackupRules.Include(r => r.Roots).FirstOrDefaultAsync(r => r.Id == id, c);
            if (rule is null) return null;
            await EnsureUniqueNameAsync(db, input.Name, id, c);
            Apply(rule, input);
            db.BackupRuleRoots.RemoveRange(rule.Roots);
            rule.Roots = await ResolveRootsAsync(db, resolved, c);
            return rule;
        }, ct);
    }

    public async Task<BackupRule?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.BackupRules.AsNoTracking().Include(r => r.Roots).FirstOrDefaultAsync(r => r.Id == id, ct);
    }

    public async Task<IReadOnlyList<BackupRule>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.BackupRules.AsNoTracking().Include(r => r.Roots).OrderBy(r => r.Name).ToListAsync(ct);
    }

    public Task<bool> DeleteAsync(long id, CancellationToken ct = default)
        => writer.WriteAsync(async (db, c) =>
        {
            var rule = await db.BackupRules.FirstOrDefaultAsync(r => r.Id == id, c);
            if (rule is null) return false;
            // Roots cascade; Jobs keep history with RuleId set to null. ContentObjects are untouched and no S3 call is made.
            db.BackupRules.Remove(rule);
            return true;
        }, ct);

    private sealed record ResolvedRoot(VolumeInfo Volume, string RelRoot);

    private async Task<List<ResolvedRoot>> ValidateAsync(BackupRuleInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
            throw new RuleValidationException("Name", "a name is required");
        if (CronValidator.Validate(input.Cron) is { } cronError)
            throw new RuleValidationException("Cron", cronError);
        if (input.Roots is null || input.Roots.Count == 0)
            throw new RuleValidationException("Roots", "at least one root is required");

        var known = await volumes.ListVolumesAsync(ct);
        var mounts = known.Where(v => !string.IsNullOrEmpty(v.MountPath)).ToList();
        var result = new List<ResolvedRoot>();
        for (var i = 0; i < input.Roots.Count; i++)
        {
            var field = $"Roots[{i}]";
            var path = PathConfinement.Normalize(input.Roots[i])
                ?? throw new RuleValidationException(field, "path is not a valid absolute path");
            VolumeInfo? best = null;
            string? bestMount = null;
            foreach (var v in mounts)
            {
                var mount = PathConfinement.Normalize(v.MountPath);
                if (mount is null || !PathConfinement.IsConfined(path, [mount])) continue;
                if (bestMount is null || mount.Length > bestMount.Length) { best = v; bestMount = mount; }
            }
            if (best is null || bestMount is null)
                throw new RuleValidationException(field, "path is outside every known volume");
            var rel = Path.GetRelativePath(bestMount, path).Replace('\\', '/');
            if (rel == ".") rel = "";
            result.Add(new ResolvedRoot(best, rel));
        }
        return result;
    }

    private static void Apply(BackupRule rule, BackupRuleInput input)
    {
        rule.Name = input.Name.Trim();
        rule.Includes = [.. input.Includes ?? []];
        rule.Excludes = [.. input.Excludes ?? []];
        rule.Cron = string.IsNullOrWhiteSpace(input.Cron) ? null : input.Cron.Trim();
        rule.WatchEnabled = input.WatchEnabled;
        rule.CatchUp = input.CatchUp;
        rule.EncryptionMode = input.EncryptionMode;
        rule.DestPrefix = input.DestPrefix ?? "";
        // Null keeps the current value: true for a new rule (entity default), the stored value on update.
        if (input.SkipVcs is { } skipVcs) rule.SkipVcs = skipVcs;
        if (input.RespectIgnoreFiles is { } respect) rule.RespectIgnoreFiles = respect;
    }

    private async Task<List<BackupRuleRoot>> ResolveRootsAsync(BackupDbContext db, List<ResolvedRoot> roots, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var result = new List<BackupRuleRoot>();
        foreach (var r in roots.DistinctBy(r => (r.Volume.FsUuid, r.RelRoot)))
        {
            var vol = await db.Volumes.FirstOrDefaultAsync(v => v.FsUuid == r.Volume.FsUuid, ct);
            if (vol is null)
            {
                vol = new Volume { FsUuid = r.Volume.FsUuid };
                db.Volumes.Add(vol);
            }
            vol.Label = r.Volume.Label;
            vol.MountPath = r.Volume.MountPath;
            vol.IsExternal = r.Volume.IsExternal;
            vol.TotalBytes = r.Volume.TotalBytes;
            vol.FreeBytes = r.Volume.FreeBytes;
            vol.LastSeenAt = now;
            result.Add(new BackupRuleRoot { Volume = vol, RelRoot = r.RelRoot });
        }
        return result;
    }

    private static async Task EnsureUniqueNameAsync(BackupDbContext db, string name, long? selfId, CancellationToken ct)
    {
        var trimmed = name.Trim();
        if (await db.BackupRules.AnyAsync(r => r.Name == trimmed && r.Id != (selfId ?? 0), ct))
            throw new RuleValidationException("Name", "a rule with this name already exists");
    }
}
