using BackupManager.Core.Data;

namespace BackupManager.Core.Jobs;

/// <summary>Executes one type of Job. Handlers are resumable: they start from <see cref="JobContext.Checkpoint"/>.</summary>
public interface IJobHandler
{
    JobType Type { get; }

    /// <summary>
    /// Runs the Job. Call <see cref="JobContext.CompleteItemAsync"/> after every processed item. Throw to signal a failure
    /// (retried up to the retry limit unless it is a <see cref="NonRetryableJobException"/>). Honor <paramref name="cancellationToken"/>.
    /// </summary>
    Task<JobResult> ExecuteAsync(JobContext context, CancellationToken cancellationToken);
}

public enum JobResultKind { Succeeded, Paused, Failed }

/// <summary>Outcome returned by a handler.</summary>
public sealed record JobResult(JobResultKind Kind, string? Error = null)
{
    public static JobResult Succeeded { get; } = new(JobResultKind.Succeeded);
    /// <summary>Return when <see cref="JobContext.CompleteItemAsync"/> reported that a pause was requested.</summary>
    public static JobResult Paused { get; } = new(JobResultKind.Paused);
    /// <summary>Fail the Job without retrying, for example after a Safety_Stop.</summary>
    public static JobResult Failed(string error) => new(JobResultKind.Failed, error);
}

/// <summary>A failure that must not be retried, such as invalid AWS credentials (Requirement 6.9).</summary>
public sealed class NonRetryableJobException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>What a handler sees while running.</summary>
public sealed class JobContext
{
    private readonly Func<string?, string?, CancellationToken, Task<bool>> _completeItem;

    internal JobContext(long jobId, JobType type, long? ruleId, string? checkpoint, int attempt,
        Func<string?, string?, CancellationToken, Task<bool>> completeItem)
    {
        JobId = jobId;
        Type = type;
        RuleId = ruleId;
        Checkpoint = checkpoint;
        Attempt = attempt;
        _completeItem = completeItem;
    }

    public long JobId { get; }
    public JobType Type { get; }
    public long? RuleId { get; }

    /// <summary>JSON checkpoint saved by the previous run, or null on a fresh start.</summary>
    public string? Checkpoint { get; }

    /// <summary>Number of failed runs so far.</summary>
    public int Attempt { get; }

    /// <summary>
    /// Persists the checkpoint and progress (Requirement 9.3). Returns false when the user requested a pause. In that case the
    /// handler should stop and return <see cref="JobResult.Paused"/>.
    /// </summary>
    public Task<bool> CompleteItemAsync(string? checkpoint, string? progress, CancellationToken cancellationToken = default)
        => _completeItem(checkpoint, progress, cancellationToken);
}

/// <summary>User-facing Job controls (Requirements 9.5 to 9.9).</summary>
public interface IJobController
{
    /// <summary>Requests a pause. The Job becomes Paused after its current item. False when the Job is not Running.</summary>
    Task<bool> PauseAsync(long jobId, CancellationToken cancellationToken = default);
    Task<bool> ResumeAsync(long jobId, CancellationToken cancellationToken = default);
    Task<bool> CancelAsync(long jobId, CancellationToken cancellationToken = default);
    Task<bool> RetryAsync(long jobId, CancellationToken cancellationToken = default);
}
