using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Tests;

public sealed class JobEventPublisherTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-events-" + Guid.NewGuid().ToString("N"));
    private ServiceProvider _sp = null!;

    public async Task InitializeAsync()
    {
        _sp = new ServiceCollection()
            .AddLogging()
            .AddBackupManagerDatabase(Path.Combine(_dir, "test.db"))
            .AddSingleton(TimeProvider.System)
            .AddJobEventPublisher()
            .AddSingleton<IJobQueue, JobQueue>()
            .BuildServiceProvider();
        await _sp.MigrateBackupManagerDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _sp.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private async Task<List<JobEvent>> EventsAsync(long jobId)
    {
        await using var db = await _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>().CreateDbContextAsync();
        return await db.JobEvents.Where(e => e.JobId == jobId).OrderBy(e => e.Id).ToListAsync();
    }

    [Fact]
    public async Task State_changes_are_broadcast_and_persisted()
    {
        var queue = _sp.GetRequiredService<IJobQueue>();
        var publisher = _sp.GetRequiredService<IJobEventPublisher>();
        using var sub = publisher.Subscribe();

        var id = await queue.EnqueueAsync(JobType.Backup, null, JobTrigger.Manual);
        await queue.ClaimNextAsync(1);
        await queue.TransitionAsync(id, JobOperation.Fail, j => j.Error = "boom");

        var states = new List<JobStateChanged>();
        while (sub.Reader.TryRead(out var n)) states.Add(Assert.IsType<JobStateChanged>(n));
        Assert.Equal([JobState.Queued, JobState.Running, JobState.Failed], states.Select(s => s.State));
        Assert.Equal("boom", states[^1].Error);

        var rows = await EventsAsync(id);
        Assert.Equal(3, rows.Count);
        Assert.Equal(JobEventLevel.Error, rows[^1].Level);
        Assert.Contains("boom", rows[^1].Message);
    }

    [Fact]
    public async Task Checkpoint_progress_is_broadcast_and_log_entries_are_persisted()
    {
        var queue = _sp.GetRequiredService<IJobQueue>();
        var publisher = _sp.GetRequiredService<IJobEventPublisher>();
        var id = await queue.EnqueueAsync(JobType.Backup, null, JobTrigger.Manual);
        await queue.ClaimNextAsync(1);
        using var sub = publisher.Subscribe();

        var progress = new JobProgressSnapshot(100, 1000, 2, 10, "a/b.txt", 50, TimeSpan.FromSeconds(18));
        await queue.SaveCheckpointAsync(id, "{}", progress.ToJson());
        await publisher.PublishLogAsync(id, JobEventLevel.Warning, "cannot read c.txt");

        Assert.True(sub.Reader.TryRead(out var first));
        Assert.Equal(progress, Assert.IsType<JobProgressChanged>(first).Progress);
        Assert.True(sub.Reader.TryRead(out var second));
        Assert.Equal("cannot read c.txt", Assert.IsType<JobLogAppended>(second).Message);

        var rows = await EventsAsync(id);
        Assert.Contains(rows, e => e.Level == JobEventLevel.Warning && e.Message == "cannot read c.txt");
    }

    [Fact]
    public async Task Disposed_subscription_stops_receiving()
    {
        var publisher = _sp.GetRequiredService<IJobEventPublisher>();
        var sub = publisher.Subscribe();
        sub.Dispose();
        await publisher.PublishProgressAsync(1, new JobProgressSnapshot(0, null, 0, null, null, 0, null));
        Assert.False(sub.Reader.TryRead(out _));
        Assert.True(sub.Reader.Completion.IsCompleted);
    }

    [Fact]
    public void Tracker_computes_rate_and_eta()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var tracker = new JobProgressTracker(clock, bytesTotal: 1000);
        tracker.Update(0, 0, null);
        clock.Advance(TimeSpan.FromSeconds(2));
        var snap = tracker.Update(200, 1, "f");
        Assert.Equal(100, snap.BytesPerSecond, 3);
        Assert.Equal(TimeSpan.FromSeconds(8), snap.Eta);
        Assert.Equal("f", snap.CurrentFile);
    }
}
