using BackupManager.Core.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackupManager.Core.Jobs;

public enum BackupEnqueueStatus
{
    /// <summary>A new backup Job was persisted in state Queued.</summary>
    Enqueued,

    /// <summary>A backup Job for the rule is already Queued or Running, so none was added (Requirement 10.5).</summary>
    AlreadyActive,

    /// <summary>The rule does not exist (for example it was deleted), so none was added.</summary>
    RuleNotFound
}

public readonly record struct BackupEnqueueResult(BackupEnqueueStatus Status, long? JobId)
{
    public bool Enqueued => Status == BackupEnqueueStatus.Enqueued;
}

/// <summary>
/// The single gate for creating backup Jobs. Scheduler, manual run, catch-up, and Watcher all enqueue through it.
/// The "no second Queued or Running Job per rule" check and the insert happen in one transaction on the single
/// writer, so concurrent triggers cannot both succeed (Requirement 10.5).
/// </summary>
public interface IBackupJobEnqueuer
{
    Task<BackupEnqueueResult> TryEnqueueAsync(long ruleId, JobTrigger trigger, CancellationToken cancellationToken = default);
}

public sealed class BackupJobEnqueuer(IJobQueue queue) : IBackupJobEnqueuer
{
    public Task<BackupEnqueueResult> TryEnqueueAsync(long ruleId, JobTrigger trigger, CancellationToken cancellationToken = default)
        => queue.TryEnqueueBackupAsync(ruleId, trigger, cancellationToken);
}

public static class BackupJobEnqueuerServiceCollectionExtensions
{
    /// <summary>Registers the shared enqueue gate. Safe to call more than once. Requires <see cref="IJobQueue"/>.</summary>
    public static IServiceCollection AddBackupJobEnqueuer(this IServiceCollection services)
    {
        services.TryAddSingleton<IBackupJobEnqueuer, BackupJobEnqueuer>();
        return services;
    }
}
