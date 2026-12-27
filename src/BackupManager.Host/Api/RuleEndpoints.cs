using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using BackupManager.Core.Planning;
using BackupManager.Core.Rules;
using BackupManager.Core.Volumes;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Host.Api;

/// <summary>Backup rules: CRUD, manual run, and dry run (Requirements 4.x, 10.2).</summary>
internal static class RuleEndpoints
{
    public sealed record RuleRequest(
        string Name,
        List<string>? Roots,
        List<string>? Includes = null,
        List<string>? Excludes = null,
        string? Cron = null,
        bool WatchEnabled = false,
        bool CatchUp = false,
        EncryptionMode EncryptionMode = EncryptionMode.SseS3,
        string? DestPrefix = null,
        bool? SkipVcs = null,
        bool? RespectIgnoreFiles = null);

    public sealed record RuleRootDto(long VolumeId, string FsUuid, string RelRoot, string? Path);
    public sealed record LastJobDto(long Id, JobState State, DateTime? FinishedAt, string? Error);
    public sealed record RuleDto(
        long Id, string Name, IReadOnlyList<RuleRootDto> Roots, IReadOnlyList<string> Includes, IReadOnlyList<string> Excludes,
        string? Cron, bool WatchEnabled, bool CatchUp, EncryptionMode EncryptionMode, string DestPrefix,
        LastJobDto? LastJob, DateTime? NextRunUtc, bool SkipVcs, bool RespectIgnoreFiles);

    public sealed record SafetyStopDto(string Kind, string Message);
    public sealed record UploadDto(string ContentHash, string SourcePath);
    public sealed record ReferenceDto(string ContentHash, IReadOnlyList<string> Paths);
    public sealed record DryRunDto(
        IReadOnlyList<UploadDto> Uploads, IReadOnlyList<ReferenceDto> ReferenceOnly, IReadOnlyList<string> MarkForDeletion,
        IReadOnlyList<string> ClearMarks, IReadOnlyList<string> Deletes, int ManifestEntries, SafetyStopDto? SafetyStop);

    public static void MapRuleEndpoints(this RouteGroupBuilder api)
    {
        var rules = api.MapGroup("/rules");

        rules.MapGet("", async (IBackupRuleService service, IDbContextFactory<BackupDbContext> factory, IVolumeProvider volumes, CancellationToken ct) =>
            Results.Ok(await ToDtosAsync(await service.ListAsync(ct), factory, volumes, ct)));

        rules.MapGet("/{id:long}", async (long id, IBackupRuleService service, IDbContextFactory<BackupDbContext> factory, IVolumeProvider volumes, CancellationToken ct) =>
        {
            var rule = await service.GetAsync(id, ct);
            return rule is null ? ApiSupport.NotFound("Rule not found.") : Results.Ok((await ToDtosAsync([rule], factory, volumes, ct))[0]);
        });

        // Requirements 4.1 to 4.3: validation errors name the field.
        rules.MapPost("", async (RuleRequest? body, IBackupRuleService service, IDbContextFactory<BackupDbContext> factory, IVolumeProvider volumes, CancellationToken ct) =>
        {
            if (body is null) return ApiSupport.BadRequest("A rule is required.");
            var created = await service.CreateAsync(ToInput(body), ct);
            var dto = (await ToDtosAsync([(await service.GetAsync(created.Id, ct))!], factory, volumes, ct))[0];
            return Results.Created($"/api/rules/{created.Id}", dto);
        });

        rules.MapPut("/{id:long}", async (long id, RuleRequest? body, IBackupRuleService service, IDbContextFactory<BackupDbContext> factory, IVolumeProvider volumes, CancellationToken ct) =>
        {
            if (body is null) return ApiSupport.BadRequest("A rule is required.");
            var updated = await service.UpdateAsync(id, ToInput(body), ct);
            if (updated is null) return ApiSupport.NotFound("Rule not found.");
            return Results.Ok((await ToDtosAsync([(await service.GetAsync(id, ct))!], factory, volumes, ct))[0]);
        });

        // Requirement 4.5: removes the rule only. Nothing is deleted from S3.
        rules.MapDelete("/{id:long}", async (long id, IBackupRuleService service, CancellationToken ct) =>
            await service.DeleteAsync(id, ct) ? Results.NoContent() : ApiSupport.NotFound("Rule not found."));

        // Requirement 10.2.
        rules.MapPost("/{id:long}/run", async (long id, IBackupScheduler scheduler, CancellationToken ct) =>
        {
            var result = await scheduler.RunNowAsync(id, ct);
            return result.Status switch
            {
                BackupEnqueueStatus.Enqueued => Results.Accepted($"/api/jobs/{result.JobId}", new { jobId = result.JobId }),
                BackupEnqueueStatus.AlreadyActive => ApiSupport.Conflict("A backup for this rule is already queued or running."),
                _ => ApiSupport.NotFound("Rule not found."),
            };
        });

        // Requirement 4.4: planning only, through read-only abstractions.
        rules.MapPost("/{id:long}/dry-run", async (long id, IBackupRuleService service, DryRunService dryRun, CancellationToken ct) =>
        {
            if (await service.GetAsync(id, ct) is null) return ApiSupport.NotFound("Rule not found.");
            var plan = await dryRun.PlanAsync(id, ct);
            return Results.Ok(new DryRunDto(
                plan.Uploads.Select(u => new UploadDto(u.ContentHash, u.SourcePath)).ToList(),
                plan.ReferenceOnly.Select(r => new ReferenceDto(r.ContentHash, r.Paths)).ToList(),
                plan.MarkForDeletion.Select(m => m.ContentHash).ToList(),
                plan.ClearMarks,
                plan.Deletes,
                plan.Manifest.Entries.Count,
                plan.SafetyStop is { } s ? new SafetyStopDto(s.Kind.ToString(), s.Message) : null));
        });
    }

    private static BackupRuleInput ToInput(RuleRequest r) => new(
        r.Name ?? "", r.Roots ?? [], r.Includes, r.Excludes, r.Cron, r.WatchEnabled, r.CatchUp, r.EncryptionMode, r.DestPrefix ?? "",
        r.SkipVcs, r.RespectIgnoreFiles);

    private static async Task<IReadOnlyList<RuleDto>> ToDtosAsync(
        IReadOnlyList<BackupRule> rules, IDbContextFactory<BackupDbContext> factory, IVolumeProvider volumes, CancellationToken ct)
    {
        var current = await volumes.ListVolumesAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var volumeIds = rules.SelectMany(r => r.Roots).Select(r => r.VolumeId).Distinct().ToList();
        var uuids = await db.Volumes.AsNoTracking().Where(v => volumeIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, v => v.FsUuid, ct);

        var result = new List<RuleDto>();
        foreach (var rule in rules)
        {
            var roots = rule.Roots.Select(r =>
            {
                var uuid = uuids.GetValueOrDefault(r.VolumeId, "");
                return new RuleRootDto(r.VolumeId, uuid, r.RelRoot, RuleRootResolver.Resolve(new RuleRootBinding(uuid, r.RelRoot), current));
            }).ToList();

            var last = await db.Jobs.AsNoTracking()
                .Where(j => j.RuleId == rule.Id && j.Type == JobType.Backup)
                .OrderByDescending(j => j.Id)
                .Select(j => new LastJobDto(j.Id, j.State, j.FinishedAt, j.Error))
                .FirstOrDefaultAsync(ct);

            DateTime? next = null;
            if (CronValidator.TryParse(rule.Cron, out var cron))
                next = cron!.GetNextOccurrence(DateTime.UtcNow, TimeZoneInfo.Local);

            result.Add(new RuleDto(rule.Id, rule.Name, roots, rule.Includes, rule.Excludes, rule.Cron, rule.WatchEnabled,
                rule.CatchUp, rule.EncryptionMode, rule.DestPrefix, last, next, rule.SkipVcs, rule.RespectIgnoreFiles));
        }
        return result;
    }
}
