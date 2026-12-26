namespace BackupManager.Core.Planning;

/// <summary>Local state of one Backup_Rule used for planning. Read-only.</summary>
public sealed record RuleLocalState(
    IReadOnlyList<LocalFileState> Files,
    IReadOnlyList<string> MissingRoots);

/// <summary>Read-only view of the local file index for a rule.</summary>
public interface ILocalIndexReader
{
    Task<RuleLocalState> GetLocalStateAsync(long ruleId, CancellationToken ct);
}

/// <summary>Read-only view of the remote content set (S3 content objects and their deletion marks).</summary>
public interface IRemoteContentReader
{
    Task<IReadOnlyList<RemoteContentState>> ListContentAsync(long ruleId, CancellationToken ct);

    /// <summary>Hashes referenced by Manifests of other rules, which must not be deleted.</summary>
    Task<IReadOnlyCollection<string>> ListOtherReferencedHashesAsync(long ruleId, CancellationToken ct);
}

/// <summary>
/// Produces a Sync_Plan for preview. Depends only on read-only abstractions, so it cannot upload,
/// delete, mark, or write a manifest. Requirement 4.4.
/// </summary>
public sealed class DryRunService(ILocalIndexReader local, IRemoteContentReader remote, SyncPlanner planner)
{
    public async Task<SyncPlan> PlanAsync(long ruleId, CancellationToken ct = default)
    {
        var state = await local.GetLocalStateAsync(ruleId, ct).ConfigureAwait(false);
        var content = await remote.ListContentAsync(ruleId, ct).ConfigureAwait(false);
        var others = await remote.ListOtherReferencedHashesAsync(ruleId, ct).ConfigureAwait(false);
        return planner.Plan(state.Files, content, state.MissingRoots, others);
    }
}

