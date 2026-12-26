using BackupManager.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Core.Jobs;

/// <summary>Persistent Job queue on SQLite. Every state change goes through <see cref="JobStateMachine"/>.</summary>
public interface IJobQueue
{
    /// <summary>Persists a new Job in state Queued (Requirement 9.1).</summary>
    Task<long> EnqueueAsync(JobType type, long? ruleId, JobTrigger trigger, CancellationToken cancellationToken = default, string? checkpoint = null);

    /// <summary>
    /// Persists a backup Job for the rule unless one is already Queued or Running (Requirement 10.5). The check and the
    /// insert share one transaction. Prefer <see cref="IBackupJobEnqueuer"/> in callers.
    /// </summary>
    Task<BackupEnqueueResult> TryEnqueueBackupAsync(long ruleId, JobTrigger trigger, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically claims the oldest Queued Job and sets it Running (Requirement 9.2). Returns null when nothing is queued
    /// or <paramref name="concurrencyLimit"/> Jobs are already Running (Requirement 9.10).
    /// </summary>
    Task<Job?> ClaimNextAsync(int concurrencyLimit, CancellationToken cancellationToken = default);

    /// <summary>Applies <paramref name="operation"/> if the state machine allows it. Returns false otherwise.</summary>
    Task<bool> TransitionAsync(long jobId, JobOperation operation, Action<Job>? mutate = null, CancellationToken cancellationToken = default);

    /// <summary>Sets every Running Job back to Queued (Requirement 9.4). Returns the count.</summary>
    Task<int> RequeueRunningAsync(CancellationToken cancellationToken = default);

    /// <summary>Writes checkpoint and progress for a Running Job.</summary>
    Task<bool> SaveCheckpointAsync(long jobId, string? checkpoint, string? progress, CancellationToken cancellationToken = default);

    Task<Job?> GetAsync(long jobId, CancellationToken cancellationToken = default);

    /// <summary>Waits until work may be available or <paramref name="timeout"/> elapses.</summary>
    Task WaitForWorkAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// When <paramref name="publisher"/> is set, every state change is published and persisted as a JobEvent, and progress JSON
/// that parses as a <see cref="JobProgressSnapshot"/> is broadcast on checkpoint writes (Requirements 11.2, 11.3).
/// </summary>
public sealed class JobQueue(IDatabaseWriter writer, IDbContextFactory<BackupDbContext> factory, TimeProvider clock, IJobEventPublisher? publisher = null) : IJobQueue, IDisposable
{
    private readonly SemaphoreSlim _signal = new(0);

    public async Task<long> EnqueueAsync(JobType type, long? ruleId, JobTrigger trigger, CancellationToken cancellationToken = default, string? checkpoint = null)
    {
        var id = await writer.WriteAsync(async (db, ct) =>
        {
            var job = new Job { Type = type, RuleId = ruleId, Trigger = trigger, State = JobState.Queued, CreatedAt = Now, Checkpoint = checkpoint };
            db.Jobs.Add(job);
            await db.SaveChangesAsync(ct);
            return job.Id;
        }, cancellationToken);
        if (publisher is not null) await publisher.PublishStateAsync(id, JobState.Queued, null, cancellationToken);
        Wake();
        return id;
    }

    public async Task<BackupEnqueueResult> TryEnqueueBackupAsync(long ruleId, JobTrigger trigger, CancellationToken cancellationToken = default)
    {
        var result = await writer.WriteAsync(async (db, ct) =>
        {
            if (!await db.BackupRules.AnyAsync(r => r.Id == ruleId, ct))
                return new BackupEnqueueResult(BackupEnqueueStatus.RuleNotFound, null);
            if (await db.Jobs.AnyAsync(j => j.RuleId == ruleId && j.Type == JobType.Backup
                    && (j.State == JobState.Queued || j.State == JobState.Running), ct))
                return new BackupEnqueueResult(BackupEnqueueStatus.AlreadyActive, null);

            var job = new Job { Type = JobType.Backup, RuleId = ruleId, Trigger = trigger, State = JobState.Queued, CreatedAt = Now };
            db.Jobs.Add(job);
            await db.SaveChangesAsync(ct);
            return new BackupEnqueueResult(BackupEnqueueStatus.Enqueued, job.Id);
        }, cancellationToken);
        if (result.JobId is { } id)
        {
            if (publisher is not null) await publisher.PublishStateAsync(id, JobState.Queued, null, cancellationToken);
            Wake();
        }
        return result;
    }

    public async Task<Job?> ClaimNextAsync(int concurrencyLimit, CancellationToken cancellationToken = default)
    {
        var claimed = await writer.WriteAsync<Job?>(async (db, ct) =>
        {
            var running = await db.Jobs.CountAsync(j => j.State == JobState.Running, ct);
            if (running >= concurrencyLimit) return null;

            var job = await db.Jobs.Where(j => j.State == JobState.Queued).OrderBy(j => j.Id).FirstOrDefaultAsync(ct);
            if (job is null) return null;

            job.State = JobStateMachine.Next(job.State, JobOperation.Claim)!.Value;
            job.StartedAt ??= Now;
            job.FinishedAt = null;
            return job;
        }, cancellationToken);
        if (claimed is not null && publisher is not null)
            await publisher.PublishStateAsync(claimed.Id, claimed.State, null, cancellationToken);
        return claimed;
    }

    public async Task<bool> TransitionAsync(long jobId, JobOperation operation, Action<Job>? mutate = null, CancellationToken cancellationToken = default)
    {
        JobState? newState = null;
        string? newError = null;
        var applied = await writer.WriteAsync(async (db, ct) =>
        {
            var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
            if (job is null || JobStateMachine.Next(job.State, operation) is not { } next) return false;

            job.State = next;
            if (next is JobState.Succeeded or JobState.Failed or JobState.Cancelled) job.FinishedAt = Now;
            mutate?.Invoke(job);
            newState = job.State;
            newError = job.Error;
            return true;
        }, cancellationToken);
        if (applied && publisher is not null)
            await publisher.PublishStateAsync(jobId, newState!.Value, newState == JobState.Failed ? newError : null, cancellationToken);
        if (applied && operation is JobOperation.Resume or JobOperation.Retry or JobOperation.Restart) Wake();
        return applied;
    }

    public async Task<int> RequeueRunningAsync(CancellationToken cancellationToken = default)
    {
        var ids = await writer.WriteAsync(async (db, ct) =>
        {
            var jobs = await db.Jobs.Where(j => j.State == JobState.Running).ToListAsync(ct);
            foreach (var job in jobs) job.State = JobStateMachine.Next(job.State, JobOperation.Restart)!.Value;
            return jobs.Select(j => j.Id).ToList();
        }, cancellationToken);
        if (publisher is not null)
            foreach (var id in ids) await publisher.PublishStateAsync(id, JobState.Queued, null, cancellationToken);
        if (ids.Count > 0) Wake();
        return ids.Count;
    }

    public async Task<bool> SaveCheckpointAsync(long jobId, string? checkpoint, string? progress, CancellationToken cancellationToken = default)
    {
        var saved = await writer.WriteAsync(async (db, ct) =>
        {
            var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId && j.State == JobState.Running, ct);
            if (job is null) return false;
            job.Checkpoint = checkpoint;
            job.Progress = progress;
            return true;
        }, cancellationToken);
        if (saved && publisher is not null && JobProgressSnapshot.TryParse(progress) is { } snapshot)
            await publisher.PublishProgressAsync(jobId, snapshot, cancellationToken);
        return saved;
    }

    public async Task<Job?> GetAsync(long jobId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
    }

    public async Task WaitForWorkAsync(TimeSpan timeout, CancellationToken cancellationToken)
        => await _signal.WaitAsync(timeout, cancellationToken);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private void Wake()
    {
        if (_signal.CurrentCount == 0) _signal.Release();
    }

    public void Dispose() => _signal.Dispose();
}
