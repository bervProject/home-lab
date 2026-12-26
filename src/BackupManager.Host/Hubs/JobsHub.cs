using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using BackupManager.Core.Volumes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Host.Hubs;

/// <summary>Client method names emitted by <see cref="JobsHub"/>.</summary>
public static class JobsHubEvents
{
    public const string JobUpdated = "JobUpdated";
    public const string JobProgress = "JobProgress";
    public const string LogAppended = "LogAppended";
    public const string VolumeChanged = "VolumeChanged";
    /// <summary>Full state sent to a client right after it connects or reconnects (Requirement 11.6).</summary>
    public const string Snapshot = "Snapshot";
}

public sealed record JobSummaryDto(
    long Id, JobType Type, long? RuleId, JobState State, int Attempt,
    JobProgressSnapshot? Progress, DateTime CreatedAt, DateTime? StartedAt, DateTime? FinishedAt, string? Error);

public sealed record JobUpdatedDto(long JobId, DateTime At, JobState State, string? Error);
public sealed record JobProgressDto(long JobId, DateTime At, JobProgressSnapshot Progress);
public sealed record LogAppendedDto(long JobId, DateTime At, JobEventLevel Level, string Message);
public sealed record JobsSnapshotDto(IReadOnlyList<JobSummaryDto> Jobs, IReadOnlyList<VolumeInfo> Volumes);

/// <summary>
/// Live updates for the dashboard at <c>/hubs/jobs</c>. Requires an authenticated user (Requirements 1.7, 11.1).
/// A connecting client immediately receives a <c>Snapshot</c> so it can resync after a reconnect.
/// </summary>
[Authorize]
public sealed class JobsHub(JobsSnapshotService snapshots) : Hub
{
    public override async Task OnConnectedAsync()
    {
        await base.OnConnectedAsync();
        await Clients.Caller.SendAsync(JobsHubEvents.Snapshot, await snapshots.GetAsync(Context.ConnectionAborted), Context.ConnectionAborted);
    }

    /// <summary>Returns the current state on demand.</summary>
    public Task<JobsSnapshotDto> GetSnapshot() => snapshots.GetAsync(Context.ConnectionAborted);
}

/// <summary>Builds state snapshots: unfinished Jobs, recent Jobs, and the last known volume list.</summary>
public sealed class JobsSnapshotService(IDbContextFactory<BackupDbContext> dbFactory, IVolumeProvider volumes, VolumeStateCache cache)
{
    private const int RecentJobs = 25;

    public async Task<JobsSnapshotDto> GetAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => j.State == JobState.Queued || j.State == JobState.Running || j.State == JobState.Paused)
            .OrderByDescending(j => j.Id)
            .ToListAsync(ct);
        var recent = await db.Jobs.AsNoTracking().OrderByDescending(j => j.Id).Take(RecentJobs).ToListAsync(ct);
        var all = jobs.Concat(recent).DistinctBy(j => j.Id).OrderByDescending(j => j.Id)
            .Select(j => new JobSummaryDto(j.Id, j.Type, j.RuleId, j.State, j.Attempt,
                JobProgressSnapshot.TryParse(j.Progress), j.CreatedAt, j.StartedAt, j.FinishedAt, j.Error))
            .ToList();

        var current = cache.Current ?? await SafeListAsync(ct);
        return new JobsSnapshotDto(all, current);
    }

    private async Task<IReadOnlyList<VolumeInfo>> SafeListAsync(CancellationToken ct)
    {
        try { return await volumes.ListVolumesAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return []; }
    }
}

/// <summary>Last volume list seen by <see cref="VolumeChangePoller"/>.</summary>
public sealed class VolumeStateCache
{
    private volatile IReadOnlyList<VolumeInfo>? _current;
    public IReadOnlyList<VolumeInfo>? Current { get => _current; set => _current = value; }
}
