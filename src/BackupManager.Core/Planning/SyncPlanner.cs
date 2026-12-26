namespace BackupManager.Core.Planning;

/// <summary>Planner settings. Requirements 5.5, 5.7, 5.9.</summary>
public sealed record SyncPlannerOptions
{
    /// <summary>Delay between a Content_Object becoming unreferenced and its deletion.</summary>
    public TimeSpan GracePeriod { get; init; } = TimeSpan.FromDays(7);

    /// <summary>Maximum share (0-100) of existing Content_Objects a plan may delete.</summary>
    public double MaxDeletePercent { get; init; } = 20;
}

/// <summary>A non-deleted local file with its content hash.</summary>
public sealed record LocalFileState(string RelativePath, string ContentHash);

/// <summary>A Content_Object known to exist in S3 and its deletion mark, if any.</summary>
public sealed record RemoteContentState(string ContentHash, DateTimeOffset? PendingDeleteAt);

public enum SafetyStopKind
{
    MissingRoot,
    MassDelete,
}

/// <summary>Reason a plan halted before any delete. Requirements 5.8, 5.9.</summary>
public sealed record SafetyStop(SafetyStopKind Kind, string Message);

/// <summary>Upload of one content hash, sourced from one representative path.</summary>
public sealed record PlannedUpload(string ContentHash, string SourcePath);

/// <summary>Manifest-only update for a hash that already exists in S3.</summary>
public sealed record PlannedReference(string ContentHash, IReadOnlyList<string> Paths);

public sealed record SyncPlan(
    IReadOnlyList<PlannedUpload> Uploads,
    IReadOnlyList<PlannedReference> ReferenceOnly,
    IReadOnlyList<RemoteContentState> MarkForDeletion,
    IReadOnlyList<string> ClearMarks,
    IReadOnlyList<string> Deletes,
    Manifest Manifest,
    SafetyStop? SafetyStop,
    DateTimeOffset? MarkTime)
{
    public bool IsStopped => SafetyStop is not null;
}

/// <summary>
/// Compares the local index with the remote content set and produces a Sync_Plan. Pure: no I/O.
/// Requirements 5.1-5.3, 5.5-5.9.
/// </summary>
public sealed class SyncPlanner
{
    private readonly SyncPlannerOptions _options;
    private readonly TimeProvider _time;

    public SyncPlanner(SyncPlannerOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <param name="localFiles">Non-deleted files of the rule, each with a hash.</param>
    /// <param name="remoteContent">Content_Objects currently in S3 with their deletion marks.</param>
    /// <param name="missingRoots">Rule roots that are missing or unreadable. Any entry triggers a Safety_Stop.</param>
    /// <param name="otherReferencedHashes">Hashes referenced by other rules' manifests, which must not be deleted.</param>
    /// <param name="massDeleteConfirmed">True when the user confirmed a delete above the threshold.</param>
    public SyncPlan Plan(
        IEnumerable<LocalFileState> localFiles,
        IEnumerable<RemoteContentState> remoteContent,
        IEnumerable<string>? missingRoots = null,
        IEnumerable<string>? otherReferencedHashes = null,
        bool massDeleteConfirmed = false)
    {
        ArgumentNullException.ThrowIfNull(localFiles);
        ArgumentNullException.ThrowIfNull(remoteContent);

        var missing = (missingRoots ?? []).ToList();
        if (missing.Count > 0)
        {
            return new SyncPlan([], [], [], [], [], new Manifest(),
                new SafetyStop(SafetyStopKind.MissingRoot,
                    $"Backup rule root missing or unreadable: {string.Join(", ", missing)}"),
                null);
        }

        var now = _time.GetUtcNow();
        var remote = new Dictionary<string, RemoteContentState>(StringComparer.Ordinal);
        foreach (var r in remoteContent)
            remote[Normalize(r.ContentHash)] = r with { ContentHash = Normalize(r.ContentHash) };

        var manifest = new Manifest();
        var byHash = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var f in localFiles)
        {
            manifest.Add(f.RelativePath, f.ContentHash);
            var path = Manifest.NormalizePath(f.RelativePath);
            var hash = Normalize(f.ContentHash);
            if (!byHash.TryGetValue(hash, out var paths))
                byHash[hash] = paths = [];
            paths.Add(path);
        }

        // Manifest.Add replaces duplicate paths; rebuild path lists from the final manifest.
        byHash.Clear();
        foreach (var (path, hash) in manifest.Entries)
        {
            if (!byHash.TryGetValue(hash, out var paths))
                byHash[hash] = paths = [];
            paths.Add(path);
        }

        var uploads = new List<PlannedUpload>();
        var references = new List<PlannedReference>();
        foreach (var (hash, paths) in byHash)
        {
            if (remote.ContainsKey(hash))
                references.Add(new PlannedReference(hash, paths));
            else
                uploads.Add(new PlannedUpload(hash, paths[0]));
        }

        var referenced = new HashSet<string>(byHash.Keys, StringComparer.Ordinal);
        foreach (var h in otherReferencedHashes ?? [])
            referenced.Add(Normalize(h));

        var marks = new List<RemoteContentState>();
        var clears = new List<string>();
        var deletes = new List<string>();
        foreach (var obj in remote.Values.OrderBy(o => o.ContentHash, StringComparer.Ordinal))
        {
            if (referenced.Contains(obj.ContentHash))
            {
                if (obj.PendingDeleteAt is not null)
                    clears.Add(obj.ContentHash);
            }
            else if (obj.PendingDeleteAt is null)
            {
                marks.Add(obj with { PendingDeleteAt = now + _options.GracePeriod });
            }
            else if (now >= obj.PendingDeleteAt)
            {
                deletes.Add(obj.ContentHash);
            }
        }

        SafetyStop? stop = null;
        if (deletes.Count > 0 && !massDeleteConfirmed && remote.Count > 0)
        {
            var percent = deletes.Count * 100.0 / remote.Count;
            if (percent > _options.MaxDeletePercent)
            {
                stop = new SafetyStop(SafetyStopKind.MassDelete,
                    $"Plan would delete {deletes.Count} of {remote.Count} content objects ({percent:0.#}%), above the {_options.MaxDeletePercent:0.#}% limit. Confirm in the Dashboard to proceed.");
                deletes.Clear();
            }
        }

        return new SyncPlan(uploads, references, marks, clears, deletes, manifest, stop, now);
    }

    private static string Normalize(string hash) => hash.ToLowerInvariant();
}
