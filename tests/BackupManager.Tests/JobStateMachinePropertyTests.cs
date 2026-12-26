using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using FsCheck.Xunit;
namespace BackupManager.Tests;

/// <summary>
/// Feature: local-disk-backup-manager, Property 20: Job state machine.
/// **Validates: Requirements 9.1, 9.2, 9.4, 9.5, 9.6, 9.7, 9.8, 9.9**
/// </summary>
public class JobStateMachinePropertyTests
{
    // The edges of the design.md Job Lifecycle diagram, written out independently of the implementation.
    private static readonly HashSet<(JobState From, JobState To)> DiagramEdges =
    [
        (JobState.Queued, JobState.Running),
        (JobState.Running, JobState.Paused),
        (JobState.Paused, JobState.Queued),
        (JobState.Running, JobState.Queued),
        (JobState.Running, JobState.Succeeded),
        (JobState.Running, JobState.Failed),
        (JobState.Running, JobState.Cancelled),
        (JobState.Failed, JobState.Queued),
    ];

    private static readonly JobOperation[] Operations = Enum.GetValues<JobOperation>();

    private static IEnumerable<JobOperation> ToOps(byte[] picks) =>
        picks.Select(p => Operations[p % Operations.Length]);

    /// <summary>Every transition that succeeds is a diagram edge; rejected operations leave the state unchanged.</summary>
    [Property(MaxTest = 100)]
    public bool EveryTransitionIsAllowedByTheDiagram(byte[] picks)
    {
        var state = JobState.Queued; // [*] --> Queued
        foreach (var op in ToOps(picks))
        {
            var next = JobStateMachine.Next(state, op);
            if (next is null)
            {
                if (JobStateMachine.CanApply(state, op)) return false;
                continue;
            }
            if (!DiagramEdges.Contains((state, next.Value))) return false;
            state = next.Value;
        }
        return true;
    }

    /// <summary>Succeeded and Cancelled are final: no operation leaves them.</summary>
    [Property(MaxTest = 100)]
    public bool FinalStatesAcceptNoOperation(byte[] picks)
    {
        var ops = ToOps(picks).ToList();
        return new[] { JobState.Succeeded, JobState.Cancelled }
            .All(s => JobStateMachine.IsTerminal(s) && ops.All(op => JobStateMachine.Next(s, op) is null));
    }

    /// <summary>A Job found Running at startup becomes Queued.</summary>
    [Property(MaxTest = 100)]
    public bool RunningAtStartupBecomesQueued(byte[] picks)
    {
        // Reach Running through an arbitrary valid prefix, then restart.
        var state = JobState.Queued;
        foreach (var op in ToOps(picks))
            state = JobStateMachine.Next(state, op) ?? state;
        var running = JobStateMachine.Next(state, JobOperation.Claim) is { } r ? r : JobState.Running;
        return JobStateMachine.Next(running, JobOperation.Restart) == JobState.Queued;
    }

    /// <summary>A Failed Job that is retried becomes Queued.</summary>
    [Property(MaxTest = 100)]
    public bool FailedRetriedBecomesQueued(byte[] picks)
    {
        var state = JobState.Failed;
        if (JobStateMachine.Next(state, JobOperation.Retry) != JobState.Queued) return false;
        // Retry is only valid from Failed.
        return ToOps(picks).All(op => op == JobOperation.Retry
            ? JobStateMachine.CanApply(JobState.Failed, op) && !Enum.GetValues<JobState>()
                .Where(s => s != JobState.Failed).Any(s => JobStateMachine.CanApply(s, op))
            : true);
    }

    /// <summary>Pause and Cancel apply only to Running Jobs, Resume only to Paused Jobs (9.5, 9.6, 9.7).</summary>
    [Property(MaxTest = 100)]
    public bool PauseCancelResumeAreRestricted(byte pick)
    {
        var state = Enum.GetValues<JobState>()[pick % Enum.GetValues<JobState>().Length];
        return JobStateMachine.CanApply(state, JobOperation.Pause) == (state == JobState.Running)
            && JobStateMachine.CanApply(state, JobOperation.Cancel) == (state == JobState.Running)
            && JobStateMachine.CanApply(state, JobOperation.Resume) == (state == JobState.Paused);
    }
}
