using BackupManager.Core.Planning;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public class MassDeleteThresholdPropertyTests
{
    // Feature: local-disk-backup-manager, Property 14: Mass-delete threshold stops the plan

    private static string Hash(int i) => i.ToString("x").PadLeft(64, '0');

    /// <summary>**Validates: Requirements 5.9**</summary>
    [Property(MaxTest = 200)]
    public Property ThresholdExceeded_StopsWithNoDeletes_OtherwiseReturnsDeletes()
    {
        var gen =
            from due in Gen.Choose(0, 30)
            from notDue in Gen.Choose(0, 30)
            from referenced in Gen.Choose(0, 30)
            from threshold in Gen.Choose(0, 100)
            where due + notDue + referenced > 0
            select (due, notDue, referenced, threshold);

        return Prop.ForAll(gen.ToArbitrary(), t =>
        {
            var (due, notDue, referenced, threshold) = t;
            var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var now = clock.GetUtcNow();
            var planner = new SyncPlanner(
                new SyncPlannerOptions { GracePeriod = TimeSpan.FromDays(7), MaxDeletePercent = threshold }, clock);

            var remote = new List<RemoteContentState>();
            var local = new List<LocalFileState>();
            var next = 0;
            var expectedDeletes = new List<string>();
            for (var i = 0; i < due; i++)
            {
                var h = Hash(next++);
                remote.Add(new RemoteContentState(h, now.AddDays(-1)));
                expectedDeletes.Add(h);
            }
            for (var i = 0; i < notDue; i++)
                remote.Add(new RemoteContentState(Hash(next++), now.AddDays(1)));
            for (var i = 0; i < referenced; i++)
            {
                var h = Hash(next++);
                remote.Add(new RemoteContentState(h, null));
                local.Add(new LocalFileState($"f{i}.txt", h));
            }

            var total = due + notDue + referenced;
            var exceeds = due * 100L > (long)threshold * total;

            var plan = planner.Plan(local, remote);

            if (due > 0 && exceeds)
            {
                return plan.SafetyStop is { Kind: SafetyStopKind.MassDelete }
                       && plan.Deletes.Count == 0;
            }

            return plan.SafetyStop is null
                   && plan.Deletes.OrderBy(x => x, StringComparer.Ordinal)
                       .SequenceEqual(expectedDeletes.OrderBy(x => x, StringComparer.Ordinal));
        });
    }
}
