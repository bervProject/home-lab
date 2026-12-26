using BackupManager.Core.Planning;
using FsCheck.Xunit;

namespace BackupManager.Tests;

public class UploadPlanningPropertyTests
{
    // Feature: local-disk-backup-manager, Property 11: Planner uploads each missing hash exactly once

    /// <summary>**Validates: Requirements 5.1, 5.2, 5.3**</summary>
    [Property(MaxTest = 200)]
    public bool Uploads_EqualDistinctMissingLocalHashes_EachOnce_OthersAreManifestOnly(int seed)
    {
        var rng = new Random(seed);
        // Small hash pool so duplicates and overlap with the remote set are common.
        var pool = Enumerable.Range(0, 12).Select(i => $"{i:x2}".PadLeft(64, 'a')).ToArray();

        var local = new List<LocalFileState>();
        var fileCount = rng.Next(0, 30);
        for (var i = 0; i < fileCount; i++)
            local.Add(new LocalFileState($"dir{i % 3}/file{i}.dat", pool[rng.Next(pool.Length)]));

        // Remote objects: a random subset of the pool, no deletion marks.
        var remoteHashes = pool.Where(_ => rng.Next(2) == 0).ToList();
        var remote = remoteHashes.Select(h => new RemoteContentState(h, null)).ToList();

        var plan = new SyncPlanner(new SyncPlannerOptions()).Plan(local, remote);
        if (plan.IsStopped) return false;

        var localHashes = local.Select(f => f.ContentHash).Distinct().ToList();
        var expectedUploads = localHashes.Where(h => !remoteHashes.Contains(h)).OrderBy(h => h).ToList();
        var expectedRefs = localHashes.Where(h => remoteHashes.Contains(h)).OrderBy(h => h).ToList();

        var uploadHashes = plan.Uploads.Select(u => u.ContentHash).ToList();
        var refHashes = plan.ReferenceOnly.Select(r => r.ContentHash).ToList();

        return uploadHashes.Count == uploadHashes.Distinct().Count()
            && uploadHashes.OrderBy(h => h).SequenceEqual(expectedUploads)
            && refHashes.Count == refHashes.Distinct().Count()
            && refHashes.OrderBy(h => h).SequenceEqual(expectedRefs)
            && !uploadHashes.Intersect(refHashes).Any()
            && plan.Uploads.All(u => local.Any(f => f.ContentHash == u.ContentHash
                && f.RelativePath == u.SourcePath));
    }

    [Fact]
    public void SameContentAtTwoPaths_UploadedOnce()
    {
        var h = new string('b', 64);
        var plan = new SyncPlanner(new SyncPlannerOptions()).Plan(
            [new LocalFileState("a/1", h), new LocalFileState("b/2", h)], []);

        Assert.Single(plan.Uploads);
        Assert.Empty(plan.ReferenceOnly);
    }
}
