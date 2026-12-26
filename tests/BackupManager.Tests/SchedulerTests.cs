using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using BackupManager.Core.Rules;
using BackupManager.Core.Volumes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public sealed class SchedulerTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-sched-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2030, 1, 1, 0, 30, 0, TimeSpan.Zero));
    private ServiceProvider _sp = null!;
    private Scheduler _scheduler = null!;

    private sealed class FakeVolumes(string mount) : IVolumeProvider
    {
        public Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VolumeInfo>>([new VolumeInfo("uuid-1", "Data", mount, false, 100, 50)]);
    }

    public async Task InitializeAsync()
    {
        var mount = Path.Combine(_dir, "vol");
        Directory.CreateDirectory(mount);
        _sp = new ServiceCollection()
            .AddBackupManagerDatabase(Path.Combine(_dir, "test.db"))
            .AddSingleton<TimeProvider>(_clock)
            .AddSingleton<IVolumeProvider>(new FakeVolumes(mount))
            .AddBackupRules()
            .AddSingleton<IJobQueue, JobQueue>()
            .AddBackupJobEnqueuer()
            .BuildServiceProvider();
        await _sp.MigrateBackupManagerDatabaseAsync();
        _scheduler = new Scheduler(Rules, Enqueuer, _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>(),
            _clock, NullLogger<Scheduler>.Instance, TimeZoneInfo.Utc);
    }

    public async Task DisposeAsync()
    {
        await _sp.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private IBackupRuleService Rules => _sp.GetRequiredService<IBackupRuleService>();
    private IBackupJobEnqueuer Enqueuer => _sp.GetRequiredService<IBackupJobEnqueuer>();
    private IJobQueue Queue => _sp.GetRequiredService<IJobQueue>();

    private Task<BackupRule> CreateRule(string name = "r", string? cron = "0 * * * *", bool catchUp = false)
        => Rules.CreateAsync(new BackupRuleInput(name, [Path.Combine(_dir, "vol", name)], Cron: cron, CatchUp: catchUp));

    private async Task<List<Job>> BackupJobs()
    {
        await using var db = await _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>().CreateDbContextAsync();
        return await db.Jobs.AsNoTracking().OrderBy(j => j.Id).ToListAsync();
    }

    [Fact]
    public async Task Cron_time_enqueues_one_schedule_job()
    {
        var rule = await CreateRule();
        await _scheduler.TickAsync();                 // registers due time 01:00
        Assert.Empty(await BackupJobs());

        _clock.Advance(TimeSpan.FromMinutes(31));     // 01:01
        await _scheduler.TickAsync();
        var job = Assert.Single(await BackupJobs());
        Assert.Equal(rule.Id, job.RuleId);
        Assert.Equal(JobTrigger.Schedule, job.Trigger);
        Assert.Equal(JobType.Backup, job.Type);

        await _scheduler.TickAsync();                 // same time, no repeat
        Assert.Single(await BackupJobs());
    }

    [Fact]
    public async Task Manual_run_enqueues_and_second_request_is_refused_while_active()
    {
        var rule = await CreateRule(cron: null);
        var first = await _scheduler.RunNowAsync(rule.Id);
        var second = await _scheduler.RunNowAsync(rule.Id);

        Assert.True(first.Enqueued);
        Assert.Equal(BackupEnqueueStatus.AlreadyActive, second.Status);
        var job = Assert.Single(await BackupJobs());
        Assert.Equal(JobTrigger.Manual, job.Trigger);
    }

    [Fact]
    public async Task Gate_allows_a_new_job_after_the_previous_one_finishes_and_is_per_rule()
    {
        var a = await CreateRule("a", null);
        var b = await CreateRule("b", null);
        var first = await Enqueuer.TryEnqueueAsync(a.Id, JobTrigger.Manual);
        Assert.True((await Enqueuer.TryEnqueueAsync(b.Id, JobTrigger.Manual)).Enqueued);

        await Queue.ClaimNextAsync(5);                // first job Running, still blocks
        Assert.Equal(BackupEnqueueStatus.AlreadyActive, (await Enqueuer.TryEnqueueAsync(a.Id, JobTrigger.Watcher)).Status);

        await Queue.TransitionAsync(first.JobId!.Value, JobOperation.Succeed);
        Assert.True((await Enqueuer.TryEnqueueAsync(a.Id, JobTrigger.Watcher)).Enqueued);
    }

    [Fact]
    public async Task Concurrent_triggers_create_exactly_one_job()
    {
        var rule = await CreateRule(cron: null);
        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(i => Enqueuer.TryEnqueueAsync(rule.Id, i % 2 == 0 ? JobTrigger.Manual : JobTrigger.Watcher)));
        Assert.Equal(1, results.Count(r => r.Enqueued));
        Assert.Single(await BackupJobs());
    }

    [Fact]
    public async Task Catch_up_enqueues_one_job_for_missed_run_only_when_enabled()
    {
        var withCatchUp = await CreateRule("a", "0 * * * *", catchUp: true);
        var without = await CreateRule("b", "0 * * * *", catchUp: false);
        foreach (var r in new[] { withCatchUp, without })
        {
            var id = (await Enqueuer.TryEnqueueAsync(r.Id, JobTrigger.Manual)).JobId!.Value;
            await Queue.ClaimNextAsync(5);
            await Queue.TransitionAsync(id, JobOperation.Succeed);
        }

        _clock.Advance(TimeSpan.FromHours(5));        // several hourly runs missed
        await _scheduler.CatchUpAsync();

        var catchUps = (await BackupJobs()).Where(j => j.Trigger == JobTrigger.CatchUp).ToList();
        Assert.Equal(withCatchUp.Id, Assert.Single(catchUps).RuleId);
    }

    [Fact]
    public async Task Catch_up_does_nothing_when_no_run_was_missed()
    {
        var rule = await CreateRule(catchUp: true);
        var id = (await Enqueuer.TryEnqueueAsync(rule.Id, JobTrigger.Manual)).JobId!.Value;
        await Queue.ClaimNextAsync(5);
        await Queue.TransitionAsync(id, JobOperation.Succeed);

        _clock.Advance(TimeSpan.FromMinutes(10));     // 00:40, next run is 01:00
        await _scheduler.CatchUpAsync();
        Assert.DoesNotContain(await BackupJobs(), j => j.Trigger == JobTrigger.CatchUp);
    }

    [Fact]
    public async Task Deleted_rule_stops_firing_and_cannot_be_enqueued()
    {
        var rule = await CreateRule();
        await _scheduler.TickAsync();
        await Rules.DeleteAsync(rule.Id);

        _clock.Advance(TimeSpan.FromHours(2));
        await _scheduler.TickAsync();
        Assert.Empty(await BackupJobs());
        Assert.Equal(BackupEnqueueStatus.RuleNotFound, (await _scheduler.RunNowAsync(rule.Id)).Status);
    }
}
