using BackupManager.Core.Data;

namespace BackupManager.Core.Jobs;

/// <summary>Operations that move a Job between states (design.md, Job Lifecycle).</summary>
public enum JobOperation
{
    /// <summary>A worker claims a Queued Job.</summary>
    Claim,
    /// <summary>A Running Job stops after its current item.</summary>
    Pause,
    /// <summary>The user resumes a Paused Job.</summary>
    Resume,
    /// <summary>The user cancels a Running Job.</summary>
    Cancel,
    /// <summary>A Running Job finishes its work.</summary>
    Succeed,
    /// <summary>A Running Job exhausts its retries.</summary>
    Fail,
    /// <summary>The user retries a Failed Job.</summary>
    Retry,
    /// <summary>The host restarted while the Job was Running.</summary>
    Restart,
}

/// <summary>The Job state diagram as a pure function.</summary>
public static class JobStateMachine
{
    /// <summary>Returns the next state, or null when <paramref name="operation"/> is not allowed from <paramref name="from"/>.</summary>
    public static JobState? Next(JobState from, JobOperation operation) => (from, operation) switch
    {
        (JobState.Queued, JobOperation.Claim) => JobState.Running,
        (JobState.Running, JobOperation.Pause) => JobState.Paused,
        (JobState.Paused, JobOperation.Resume) => JobState.Queued,
        (JobState.Running, JobOperation.Restart) => JobState.Queued,
        (JobState.Running, JobOperation.Succeed) => JobState.Succeeded,
        (JobState.Running, JobOperation.Fail) => JobState.Failed,
        (JobState.Running, JobOperation.Cancel) => JobState.Cancelled,
        (JobState.Failed, JobOperation.Retry) => JobState.Queued,
        _ => null,
    };

    public static bool CanApply(JobState from, JobOperation operation) => Next(from, operation) is not null;

    /// <summary>Succeeded and Cancelled are final. Failed can still be retried.</summary>
    public static bool IsTerminal(JobState state) => state is JobState.Succeeded or JobState.Cancelled;

    /// <summary>States in which a Job counts as active for the one-Job-per-rule check.</summary>
    public static bool IsActive(JobState state) => state is JobState.Queued or JobState.Running;
}
