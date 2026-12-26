using BackupManager.Core.Backup;
using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using BackupManager.Core.Settings;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Host.Api;

/// <summary>Job list, detail, and controls (Requirements 9.5 to 9.9, 11.3, 11.5).</summary>
internal static class JobEndpoints
{
    private const int DefaultTake = 100, MaxTake = 500, MaxEvents = 500, MaxItemErrors = 200;

    public sealed record JobDto(
        long Id, JobType Type, long? RuleId, string? RuleName, JobState State, JobTrigger Trigger, int Attempt,
        JobProgressSnapshot? Progress, DateTime CreatedAt, DateTime? StartedAt, DateTime? FinishedAt, string? Error);
    public sealed record JobEventDto(DateTime At, JobEventLevel Level, string Message);
    public sealed record JobItemErrorDto(string? Path, JobItemAction Action, string? Error);
    public sealed record JobDetailDto(JobDto Job, IReadOnlyList<JobEventDto> Events, IReadOnlyList<JobItemErrorDto> ItemErrors);
    public sealed record RetryRequest(bool ConfirmMassDelete = false);

    public static void MapJobEndpoints(this RouteGroupBuilder api)
    {
        var jobs = api.MapGroup("/jobs");

        jobs.MapGet("", async (JobState? state, long? ruleId, int? take, IDbContextFactory<BackupDbContext> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var query = db.Jobs.AsNoTracking().AsQueryable();
            if (state is { } s) query = query.Where(j => j.State == s);
            if (ruleId is { } r) query = query.Where(j => j.RuleId == r);
            var rows = await query.OrderByDescending(j => j.Id).Take(Math.Clamp(take ?? DefaultTake, 1, MaxTake))
                .Select(j => new { Job = j, RuleName = j.Rule!.Name }).ToListAsync(ct);
            return Results.Ok(rows.Select(x => ToDto(x.Job, x.RuleName)));
        });

        jobs.MapGet("/{id:long}", async (long id, IDbContextFactory<BackupDbContext> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var row = await db.Jobs.AsNoTracking().Where(j => j.Id == id)
                .Select(j => new { Job = j, RuleName = j.Rule!.Name }).FirstOrDefaultAsync(ct);
            if (row is null) return ApiSupport.NotFound("Job not found.");

            var events = (await db.JobEvents.AsNoTracking().Where(e => e.JobId == id)
                .OrderByDescending(e => e.Id).Take(MaxEvents).ToListAsync(ct))
                .AsEnumerable().Reverse().Select(e => new JobEventDto(e.At, e.Level, e.Message)).ToList();
            var errors = await db.JobItems.AsNoTracking().Where(i => i.JobId == id && i.State == JobItemState.Failed)
                .OrderBy(i => i.Id).Take(MaxItemErrors)
                .Select(i => new JobItemErrorDto(i.FileEntry!.RelPath, i.Action, i.Error)).ToListAsync(ct);
            return Results.Ok(new JobDetailDto(ToDto(row.Job, row.RuleName), events, errors));
        });

        jobs.MapPost("/{id:long}/pause", (long id, IDbContextFactory<BackupDbContext> f, IJobController c, CancellationToken ct) =>
            ControlAsync(id, f, ct, () => c.PauseAsync(id, ct), "Only a running job can be paused."));
        jobs.MapPost("/{id:long}/resume", (long id, IDbContextFactory<BackupDbContext> f, IJobController c, CancellationToken ct) =>
            ControlAsync(id, f, ct, () => c.ResumeAsync(id, ct), "Only a paused job can be resumed."));
        jobs.MapPost("/{id:long}/cancel", (long id, IDbContextFactory<BackupDbContext> f, IJobController c, CancellationToken ct) =>
            ControlAsync(id, f, ct, () => c.CancelAsync(id, ct), "Only a running job can be cancelled."));

        // A job that stopped on the mass-delete limit can be retried with confirmation. The confirmation applies to the next run only.
        jobs.MapPost("/{id:long}/retry", async (long id, RetryRequest? body, IDbContextFactory<BackupDbContext> factory,
            IJobController controller, ISettingsStore settings, CancellationToken ct) =>
        {
            var job = await GetAsync(id, factory, ct);
            if (job is null) return ApiSupport.NotFound("Job not found.");
            if (job.State != JobState.Failed) return ApiSupport.Conflict("Only a failed job can be retried.");
            if (body?.ConfirmMassDelete == true && job.Type == JobType.Backup && job.RuleId is { } ruleId)
                await settings.SetAsync(BackupJobHandler.MassDeleteConfirmationKey(ruleId), "1", ct);
            if (!await controller.RetryAsync(id, ct)) return ApiSupport.Conflict("Only a failed job can be retried.");
            return Results.Accepted($"/api/jobs/{id}", new { jobId = id });
        });
    }

    private static async Task<IResult> ControlAsync(long id, IDbContextFactory<BackupDbContext> factory, CancellationToken ct,
        Func<Task<bool>> action, string conflictMessage)
    {
        if (await GetAsync(id, factory, ct) is null) return ApiSupport.NotFound("Job not found.");
        return await action() ? Results.Accepted($"/api/jobs/{id}", new { jobId = id }) : ApiSupport.Conflict(conflictMessage);
    }

    private static async Task<Job?> GetAsync(long id, IDbContextFactory<BackupDbContext> factory, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct);
    }

    private static JobDto ToDto(Job j, string? ruleName) => new(
        j.Id, j.Type, j.RuleId, ruleName, j.State, j.Trigger, j.Attempt, JobProgressSnapshot.TryParse(j.Progress),
        j.CreatedAt, j.StartedAt, j.FinishedAt, j.Error);
}
