using BackupManager.Core.Configuration;
using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupManager.Tests;

public sealed class JobEngineTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-jobs-" + Guid.NewGuid().ToString("N"));
    private ServiceProvider _sp = null!;
    private IJobQueue Queue => _sp.GetRequiredService<IJobQueue>();

    public async Task InitializeAsync()
    {
        _sp = new ServiceCollection()
            .AddBackupManagerDatabase(Path.Combine(_dir, "test.db"))
            .AddSingleton(TimeProvider.System)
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

    [Theory]
    [InlineData(JobState.Queued, JobOperation.Claim, JobState.Running)]
    [InlineData(JobState.Running, JobOperation.Pause, JobState.Paused)]
    [InlineData(JobState.Paused, JobOperation.Resume, JobState.Queued)]
    [InlineData(JobState.Running, JobOperation.Restart, JobState.Queued)]
    [InlineData(JobState.Running, JobOperation.Succeed, JobState.Succeeded)]
    [InlineData(JobState.Running, JobOperation.Fail, JobState.Failed)]
    [InlineData(JobState.Running, JobOperation.Cancel, JobState.Cancelled)]
    [InlineData(JobState.Failed, JobOperation.Retry, JobState.Queued)]
    public void State_machine_allows_diagram_transitions(JobState from, JobOperation op, JobState to)
        => Assert.Equal(to, JobStateMachine.Next(from, op));

    [Fact]
    public void State_machine_has_exactly_the_diagram_transitions()
    {
        var allowed = from s in Enum.GetValues<JobState>()
                      from o in Enum.GetValues<JobOperation>()
                      where JobStateMachine.CanApply(s, o)
                      select (s, o);
        Assert.Equal(8, allowed.Count());
        Assert.Null(JobStateMachine.Next(JobState.Succeeded, JobOperation.Retry));
        Assert.Null(JobStateMachine.Next(JobState.Cancelled, JobOperation.Resume));
    }

    [Fact]
    public async Task Claim_respects_concurrency_limit_and_requeue_moves_running_to_queued()
    {
        for (var i = 0; i < 3; i++) await Queue.EnqueueAsync(JobType.Backup, null, JobTrigger.Manual);

        var a = await Queue.ClaimNextAsync(2);
        var b = await Queue.ClaimNextAsync(2);
        var c = await Queue.ClaimNextAsync(2);
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.Null(c);
        Assert.Equal(JobState.Running, a!.State);

        Assert.Equal(2, await Queue.RequeueRunningAsync());
        Assert.Equal(JobState.Queued, (await Queue.GetAsync(a.Id))!.State);
    }

    [Fact]
    public async Task Runner_checkpoints_each_item_pauses_resumes_and_succeeds()
    {
        var handler = new ItemHandler(items: 3, pauseAfterFirstItem: true);
        var (runner, cts, task) = StartRunner(handler);
        var id = await Queue.EnqueueAsync(JobType.Backup, null, JobTrigger.Manual);

        await WaitForState(id, JobState.Paused);
        var paused = (await Queue.GetAsync(id))!;
        Assert.Equal("1", paused.Checkpoint);

        Assert.True(await runner.ResumeAsync(id));
        await WaitForState(id, JobState.Succeeded);
        var done = (await Queue.GetAsync(id))!;
        Assert.Equal("3", done.Checkpoint);
        Assert.Equal(new[] { 0, 1 }, handler.StartCheckpoints);

        await Stop(cts, task);
    }

    [Fact]
    public async Task Runner_fails_after_retry_limit_and_retry_requeues()
    {
        var (runner, cts, task) = StartRunner(new ThrowingHandler(), retryLimit: 2);
        var id = await Queue.EnqueueAsync(JobType.Backup, null, JobTrigger.Manual);

        await WaitForState(id, JobState.Failed);
        var failed = (await Queue.GetAsync(id))!;
        Assert.Equal("boom", failed.Error);
        Assert.Equal(3, failed.Attempt);

        Assert.True(await runner.RetryAsync(id));
        await Stop(cts, task);
    }

    [Fact]
    public async Task Cancel_stops_a_running_job()
    {
        var handler = new BlockingHandler();
        var (runner, cts, task) = StartRunner(handler);
        var id = await Queue.EnqueueAsync(JobType.Backup, null, JobTrigger.Manual);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(await runner.CancelAsync(id));
        await WaitForState(id, JobState.Cancelled);
        await handler.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Stop(cts, task);
    }

    // ---- helpers ----

    private (JobRunner Runner, CancellationTokenSource Cts, Task Task) StartRunner(IJobHandler handler, int retryLimit = 0)
    {
        var runner = new JobRunner(Queue, [handler],
            Options.Create(new BackupManagerOptions { ConcurrencyLimit = 2 }),
            Options.Create(new JobRunnerOptions { RetryLimit = retryLimit, RetryBaseDelay = TimeSpan.Zero, PollInterval = TimeSpan.FromMilliseconds(50) }),
            NullLogger<JobRunner>.Instance);
        if (handler is ItemHandler item) item.Runner = runner;
        var cts = new CancellationTokenSource();
        return (runner, cts, runner.StartAsync(cts.Token));
    }

    private static async Task Stop(CancellationTokenSource cts, Task start)
    {
        await start;
        cts.Cancel();
        cts.Dispose();
    }

    private async Task<Job> WaitForState(long id, JobState state)
    {
        for (var i = 0; i < 200; i++)
        {
            var job = await Queue.GetAsync(id);
            if (job!.State == state) return job;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Job {id} did not reach {state}.");
    }

    private sealed class ItemHandler(int items, bool pauseAfterFirstItem) : IJobHandler
    {
        public JobType Type => JobType.Backup;
        public List<int> StartCheckpoints { get; } = [];
        private bool _paused;

        public async Task<JobResult> ExecuteAsync(JobContext context, CancellationToken ct)
        {
            var done = int.Parse(context.Checkpoint ?? "0");
            StartCheckpoints.Add(done);
            while (done < items)
            {
                done++;
                if (pauseAfterFirstItem && !_paused && done == 1)
                {
                    _paused = true;
                    await ((IJobController)Runner!).PauseAsync(context.JobId, ct);
                }
                if (!await context.CompleteItemAsync(done.ToString(), $"{{\"files\":{done}}}", ct))
                    return JobResult.Paused;
            }
            return JobResult.Succeeded;
        }

        public JobRunner? Runner { get; set; }
    }

    private sealed class ThrowingHandler : IJobHandler
    {
        public JobType Type => JobType.Backup;
        public Task<JobResult> ExecuteAsync(JobContext context, CancellationToken ct) => throw new InvalidOperationException("boom");
    }

    private sealed class BlockingHandler : IJobHandler
    {
        public JobType Type => JobType.Backup;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<JobResult> ExecuteAsync(JobContext context, CancellationToken ct)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
            return JobResult.Succeeded;
        }
    }
}
