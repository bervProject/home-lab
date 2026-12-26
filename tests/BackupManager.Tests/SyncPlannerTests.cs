using BackupManager.Core.Planning;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BackupManager.Tests;

public class SyncPlannerTests
{
    private static readonly string H1 = new('a', 64);
    private static readonly string H2 = new('b', 64);
    private static readonly string H3 = new('c', 64);
    private static readonly TimeSpan Grace = TimeSpan.FromDays(7);

    private static (SyncPlanner Planner, FakeTimeProvider Clock) Create(double maxPercent = 100)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return (new SyncPlanner(new SyncPlannerOptions { GracePeriod = Grace, MaxDeletePercent = maxPercent }, clock), clock);
    }

    [Fact]
    public void Uploads_each_missing_hash_once_and_references_existing_hashes()
    {
        var (planner, _) = Create();
        var plan = planner.Plan(
            [new("a.txt", H1), new(@"dir\b.txt", H1), new("c.txt", H2)],
            [new RemoteContentState(H2, null)]);

        var upload = Assert.Single(plan.Uploads);
        Assert.Equal(H1, upload.ContentHash);
        var reference = Assert.Single(plan.ReferenceOnly);
        Assert.Equal(H2, reference.ContentHash);
        Assert.Equal(3, plan.Manifest.Count);
        Assert.Null(plan.SafetyStop);
    }

    [Fact]
    public void Unreferenced_object_is_marked_then_cleared_when_referenced_again()
    {
        var (planner, clock) = Create();
        var marked = planner.Plan([], [new RemoteContentState(H1, null)]);
        var mark = Assert.Single(marked.MarkForDeletion);
        Assert.Equal(clock.GetUtcNow() + Grace, mark.PendingDeleteAt);

        var cleared = planner.Plan([new("a.txt", H1)], [mark]);
        Assert.Equal([H1], cleared.ClearMarks);
        Assert.Empty(cleared.Deletes);
    }

    [Fact]
    public void Delete_happens_only_after_grace_period()
    {
        var (planner, clock) = Create();
        var remote = new[] { new RemoteContentState(H1, clock.GetUtcNow() + Grace) };

        clock.Advance(Grace - TimeSpan.FromSeconds(1));
        Assert.Empty(planner.Plan([], remote).Deletes);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([H1], planner.Plan([], remote).Deletes);
    }

    [Fact]
    public void Missing_root_stops_with_no_deletes_or_marks()
    {
        var (planner, clock) = Create();
        var plan = planner.Plan([], [new RemoteContentState(H1, clock.GetUtcNow().AddDays(-1))], ["/mnt/usb"]);

        Assert.Equal(SafetyStopKind.MissingRoot, plan.SafetyStop!.Kind);
        Assert.Empty(plan.Deletes);
        Assert.Empty(plan.MarkForDeletion);
    }

    [Fact]
    public void Deletes_above_threshold_stop_unless_confirmed()
    {
        var (planner, clock) = Create(maxPercent: 50);
        var due = clock.GetUtcNow().AddDays(-1);
        RemoteContentState[] remote = [new(H1, due), new(H2, due), new(H3, null)];

        var stopped = planner.Plan([new("c.txt", H3)], remote);
        Assert.Equal(SafetyStopKind.MassDelete, stopped.SafetyStop!.Kind);
        Assert.Empty(stopped.Deletes);

        var confirmed = planner.Plan([new("c.txt", H3)], remote, massDeleteConfirmed: true);
        Assert.Null(confirmed.SafetyStop);
        Assert.Equal(2, confirmed.Deletes.Count);
    }

    [Fact]
    public void Deletes_at_threshold_are_allowed()
    {
        var (planner, clock) = Create(maxPercent: 50);
        var due = clock.GetUtcNow().AddDays(-1);
        var plan = planner.Plan([new("b.txt", H2)], [new(H1, due), new(H2, null)]);

        Assert.Null(plan.SafetyStop);
        Assert.Equal([H1], plan.Deletes);
    }

    [Fact]
    public void Hash_referenced_by_other_rule_is_not_marked()
    {
        var (planner, _) = Create();
        var plan = planner.Plan([], [new RemoteContentState(H1, null)], otherReferencedHashes: [H1]);
        Assert.Empty(plan.MarkForDeletion);
    }
}
