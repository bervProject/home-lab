using BackupManager.Core.Jobs;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public sealed class WatcherCoalescingPropertyTests
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Feature: local-disk-backup-manager, Property 22: Watcher coalescing.
    /// For any burst of filesystem events for one rule where each event arrives within the debounce interval of the
    /// previous one, exactly one callback (one incremental Job) fires, and only after the quiet period.
    /// **Validates: Requirements 10.3**
    /// </summary>
    [Property(MaxTest = 200)]
    public bool Burst_Within_Debounce_Yields_Exactly_One_Callback(byte[] gapsMs, byte ruleSeed)
    {
        // Up to 20 events; each gap is < debounce (0..29.9s) so the total stays below MaxDelay.
        var gaps = gapsMs.Take(20).Select(g => TimeSpan.FromMilliseconds(g * 117)).ToList();
        var ruleId = ruleSeed + 1L;
        var clock = new FakeTimeProvider();
        var fired = new List<long>();
        using var debouncer = new WatchEventDebouncer(clock, Debounce, MaxDelay, fired.Add);

        debouncer.Notify(ruleId);
        foreach (var gap in gaps)
        {
            clock.Advance(gap);
            debouncer.Notify(ruleId);
        }

        var ok = fired.Count == 0 && debouncer.PendingCount == 1;

        clock.Advance(Debounce - TimeSpan.FromMilliseconds(1));
        ok &= fired.Count == 0;

        clock.Advance(TimeSpan.FromMilliseconds(1));
        ok &= fired.Count == 1 && fired[0] == ruleId && debouncer.PendingCount == 0;

        clock.Advance(TimeSpan.FromHours(1));
        ok &= fired.Count == 1;
        return ok;
    }

    [Fact]
    public void Bursts_For_Different_Rules_Are_Coalesced_Independently()
    {
        var clock = new FakeTimeProvider();
        var fired = new List<long>();
        using var debouncer = new WatchEventDebouncer(clock, Debounce, MaxDelay, fired.Add);

        for (var i = 0; i < 5; i++)
        {
            debouncer.Notify(1);
            debouncer.Notify(2);
            clock.Advance(TimeSpan.FromSeconds(5));
        }
        clock.Advance(Debounce);

        Assert.Equal([1L, 2L], fired.Order().ToList());
    }
}
