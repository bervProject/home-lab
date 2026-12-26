using BackupManager.Core.Planning;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public sealed class DeletionMarkingPropertyTests
{
    private const int ObjectCount = 4;
    private static readonly TimeSpan Grace = TimeSpan.FromHours(1);

    // Advances cluster around the grace period so just-before, exactly-at and just-after are all exercised.
    private static readonly TimeSpan[] Advances =
    [
        TimeSpan.Zero, TimeSpan.FromMinutes(30), Grace - TimeSpan.FromSeconds(1), Grace,
        Grace + TimeSpan.FromSeconds(1), TimeSpan.FromHours(2),
    ];

    private static string Hash(int i) => new string((char)('a' + i), 64);

    /// <summary>
    /// Feature: local-disk-backup-manager, Property 13: Deletion marking follows references.
    /// For any sequence of Manifest states and a fake clock, a Content_Object is marked for deletion at
    /// t + Grace_Period when it becomes unreferenced, the mark clears if it is referenced again, and it is
    /// deleted only when the Grace_Period has elapsed while still unreferenced.
    /// **Validates: Requirements 5.5, 5.6, 5.7**
    /// </summary>
    [Property(MaxTest = 200)]
    public bool Deletion_Marking_Follows_References((byte Mask, byte Advance)[] steps)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var planner = new SyncPlanner(
            new SyncPlannerOptions { GracePeriod = Grace, MaxDeletePercent = 100 }, clock);

        // Remote state as the S3/database would hold it, updated only by applying plans.
        var remote = Enumerable.Range(0, ObjectCount)
            .ToDictionary(Hash, h => (DateTimeOffset?)null);
        // Independent model of expected marks.
        var expectedMark = remote.Keys.ToDictionary(h => h, _ => (DateTimeOffset?)null);

        var ok = true;
        foreach (var (mask, advance) in steps)
        {
            clock.Advance(Advances[advance % Advances.Length]);
            var now = clock.GetUtcNow();

            var referenced = Enumerable.Range(0, ObjectCount)
                .Where(i => (mask & (1 << i)) != 0).Select(Hash).ToHashSet();
            var local = referenced.Select((h, n) => new LocalFileState($"dir/file{n}.bin", h)).ToList();

            var plan = planner.Plan(local, remote.Select(kv => new RemoteContentState(kv.Key, kv.Value)));
            ok &= !plan.IsStopped;

            var marked = plan.MarkForDeletion.ToDictionary(m => m.ContentHash);
            var cleared = plan.ClearMarks.ToHashSet();
            var deleted = plan.Deletes.ToHashSet();

            foreach (var hash in remote.Keys.ToList())
            {
                var mark = expectedMark[hash];
                if (referenced.Contains(hash))
                {
                    ok &= !marked.ContainsKey(hash) && !deleted.Contains(hash);
                    ok &= cleared.Contains(hash) == (mark is not null);
                    expectedMark[hash] = null;
                }
                else if (mark is null)
                {
                    ok &= marked.TryGetValue(hash, out var m) && m.PendingDeleteAt == now + Grace;
                    ok &= !deleted.Contains(hash) && !cleared.Contains(hash);
                    expectedMark[hash] = now + Grace;
                }
                else if (now >= mark)
                {
                    ok &= deleted.Contains(hash) && !marked.ContainsKey(hash) && !cleared.Contains(hash);
                    expectedMark.Remove(hash);
                }
                else
                {
                    ok &= !deleted.Contains(hash) && !marked.ContainsKey(hash) && !cleared.Contains(hash);
                }
            }

            // Anything deleted must have been unreferenced for at least the grace period.
            ok &= deleted.All(h => !referenced.Contains(h));

            // Apply the plan to the remote state.
            foreach (var h in cleared) remote[h] = null;
            foreach (var (h, m) in marked) remote[h] = m.PendingDeleteAt;
            foreach (var h in deleted) remote.Remove(h);
        }

        return ok;
    }
}
