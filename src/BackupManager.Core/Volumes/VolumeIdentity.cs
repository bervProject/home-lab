using BackupManager.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Core.Volumes;

/// <summary>A Backup_Rule root bound to a Volume identifier and a root relative to the volume.</summary>
public sealed record RuleRootBinding(string FsUuid, string RelRoot);

/// <summary>Outcome of resolving one rule root. <see cref="ResolvedPath"/> is null when the Volume is not currently mounted.</summary>
public sealed record ResolvedRoot(RuleRootBinding Binding, string? ResolvedPath);

/// <summary>
/// Pure resolver: rules follow the Volume identifier, never the drive letter or mount path.
/// </summary>
public static class RuleRootResolver
{
    /// <summary>Resolves a root against the current mount path of its Volume, or null when the Volume is absent or unmounted.</summary>
    public static string? Resolve(RuleRootBinding binding, IEnumerable<VolumeInfo> currentVolumes, char separator)
    {
        var volume = currentVolumes.FirstOrDefault(v =>
            string.Equals(v.FsUuid, binding.FsUuid, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(v.MountPath));
        return volume is null ? null : Combine(volume.MountPath, binding.RelRoot, separator);
    }

    public static string? Resolve(RuleRootBinding binding, IEnumerable<VolumeInfo> currentVolumes)
        => Resolve(binding, currentVolumes, Path.DirectorySeparatorChar);

    public static IReadOnlyList<ResolvedRoot> ResolveAll(IEnumerable<RuleRootBinding> bindings, IEnumerable<VolumeInfo> currentVolumes, char separator)
    {
        var volumes = currentVolumes as IReadOnlyCollection<VolumeInfo> ?? currentVolumes.ToList();
        return bindings.Select(b => new ResolvedRoot(b, Resolve(b, volumes, separator))).ToList();
    }

    public static IReadOnlyList<ResolvedRoot> ResolveAll(IEnumerable<RuleRootBinding> bindings, IEnumerable<VolumeInfo> currentVolumes)
        => ResolveAll(bindings, currentVolumes, Path.DirectorySeparatorChar);

    /// <summary>Joins a mount path and a forward-slash relative root using <paramref name="separator"/>.</summary>
    public static string Combine(string mountPath, string relRoot, char separator)
    {
        var rel = relRoot.Replace('/', separator).Replace('\\', separator).Trim(separator);
        if (rel.Length == 0) return mountPath;
        var mount = mountPath.Length > 1 ? mountPath.TrimEnd('/', '\\') : mountPath;
        if (mount.Length == 0 || mount[^1] == separator) return mount + rel;
        return mount + separator + rel;
    }
}

/// <summary>Reconciles discovered volumes with Volume rows, keyed by <see cref="Volume.FsUuid"/>.</summary>
public static class VolumeRegistry
{
    /// <summary>
    /// Upserts a row per discovered volume by FsUuid, updating MountPath, capacity, label, external flag and LastSeenAt.
    /// Volumes not currently present keep their last known values; their MountPath is cleared so rules do not resolve to a stale path.
    /// </summary>
    public static async Task<IReadOnlyList<Volume>> SyncAsync(
        BackupDbContext db, IEnumerable<VolumeInfo> discovered, DateTime nowUtc, CancellationToken ct = default)
    {
        var infos = discovered.GroupBy(v => v.FsUuid, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        var existing = await db.Volumes.ToListAsync(ct);
        var byId = existing.ToDictionary(v => v.FsUuid, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var info in infos)
        {
            seen.Add(info.FsUuid);
            if (!byId.TryGetValue(info.FsUuid, out var row))
            {
                row = new Volume { FsUuid = info.FsUuid };
                db.Volumes.Add(row);
                existing.Add(row);
            }
            Apply(row, info, nowUtc);
        }

        foreach (var row in existing.Where(v => !seen.Contains(v.FsUuid)))
            row.MountPath = null;

        await db.SaveChangesAsync(ct);
        return existing;
    }

    public static void Apply(Volume row, VolumeInfo info, DateTime nowUtc)
    {
        row.Label = info.Label;
        row.MountPath = info.MountPath;
        row.IsExternal = info.IsExternal;
        row.TotalBytes = info.TotalBytes;
        row.FreeBytes = info.FreeBytes;
        row.LastSeenAt = nowUtc;
    }

    /// <summary>Loads rule root bindings (volume identifier plus relative root) for a rule.</summary>
    public static async Task<IReadOnlyList<RuleRootBinding>> LoadBindingsAsync(BackupDbContext db, long ruleId, CancellationToken ct = default)
        => await db.Set<BackupRuleRoot>().Where(r => r.RuleId == ruleId)
            .Select(r => new RuleRootBinding(r.Volume!.FsUuid, r.RelRoot)).ToListAsync(ct);
}
