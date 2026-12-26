using System.Collections.Concurrent;
using BackupManager.Core.Configuration;
using BackupManager.Core.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupManager.Core.Jobs;

/// <summary>Retry behavior of the Job_Runner. Bind from "BackupManager:Jobs" if needed.</summary>
public sealed class JobRunnerOptions
{
    public const string SectionName = "BackupManager:Jobs";

    /// <summary>Retries after the first failed run before the Job becomes Failed (Requirement 9.8).</summary>
    public int RetryLimit { get; set; } = 3;

    /// <summary>Base delay between runs. Doubles on each retry.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Upper bound for one retry delay.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How often an idle runner polls for Jobs when no wake signal arrives.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);
}

/// <summary>Claims Queued Jobs and executes them with a handler, up to the configured concurrency limit.</summary>
public sealed class JobRunner : BackgroundService, IJobController
{
    private sealed class RunningJob(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;
        public volatile bool PauseRequested;
    }

    private readonly IJobQueue _queue;
    private readonly Dictionary<JobType, IJobHandler> _handlers;
    private readonly BackupManagerOptions _options;
    private readonly JobRunnerOptions _runnerOptions;
    private readonly ILogger<JobRunner> _logger;
    private readonly ConcurrentDictionary<long, RunningJob> _running = new();

    public JobRunner(IJobQueue queue, IEnumerable<IJobHandler> handlers, IOptions<BackupManagerOptions> options,
        IOptions<JobRunnerOptions> runnerOptions, ILogger<JobRunner> logger)
    {
        _queue = queue;
        _handlers = handlers.ToDictionary(h => h.Type);
        _options = options.Value;
        _runnerOptions = runnerOptions.Value;
        _logger = logger;
    }

    // ---- Controls ----

    public Task<bool> PauseAsync(long jobId, CancellationToken cancellationToken = default)
    {
        if (!_running.TryGetValue(jobId, out var run)) return Task.FromResult(false);
        run.PauseRequested = true;
        return Task.FromResult(true);
    }

    public Task<bool> ResumeAsync(long jobId, CancellationToken cancellationToken = default)
        => _queue.TransitionAsync(jobId, JobOperation.Resume, cancellationToken: cancellationToken);

    public async Task<bool> CancelAsync(long jobId, CancellationToken cancellationToken = default)
    {
        var ok = await _queue.TransitionAsync(jobId, JobOperation.Cancel, cancellationToken: cancellationToken);
        if (ok && _running.TryGetValue(jobId, out var run)) run.Cts.Cancel();
        return ok;
    }

    public Task<bool> RetryAsync(long jobId, CancellationToken cancellationToken = default)
        => _queue.TransitionAsync(jobId, JobOperation.Retry, j =>
        {
            j.Attempt = 0;
            j.Error = null;
            j.FinishedAt = null;
        }, cancellationToken);

    // ---- Run loop ----

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var requeued = await _queue.RequeueRunningAsync(stoppingToken);
        if (requeued > 0) _logger.LogInformation("Requeued {Count} Job(s) that were Running at startup", requeued);

        var workers = new List<Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                workers.RemoveAll(t => t.IsCompleted);

                Job? job = null;
                if (workers.Count < _options.ConcurrencyLimit)
                    job = await _queue.ClaimNextAsync(_options.ConcurrencyLimit, stoppingToken);

                if (job is not null)
                {
                    var run = new RunningJob(CancellationTokenSource.CreateLinkedTokenSource(stoppingToken));
                    _running[job.Id] = run;
                    workers.Add(Task.Run(() => RunJobAsync(job, run, stoppingToken), CancellationToken.None));
                    continue;
                }

                try { await _queue.WaitForWorkAsync(_runnerOptions.PollInterval, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
        catch (OperationCanceledException) { }

        // Running Jobs stay Running in the database. They are requeued at the next startup.
        await Task.WhenAll(workers);
    }

    private async Task RunJobAsync(Job job, RunningJob run, CancellationToken stoppingToken)
    {
        try
        {
            if (!_handlers.TryGetValue(job.Type, out var handler))
            {
                await _queue.TransitionAsync(job.Id, JobOperation.Fail, j => j.Error = $"No handler for job type {job.Type}.", CancellationToken.None);
                return;
            }

            var attempt = job.Attempt;
            var checkpoint = job.Checkpoint;
            while (true)
            {
                var context = new JobContext(job.Id, job.Type, job.RuleId, checkpoint, attempt, async (cp, progress, ct) =>
                {
                    await _queue.SaveCheckpointAsync(job.Id, cp, progress, ct);
                    return !run.PauseRequested;
                });

                try
                {
                    var result = await handler.ExecuteAsync(context, run.Cts.Token);
                    await ApplyResultAsync(job.Id, result, run);
                    return;
                }
                catch (OperationCanceledException) when (run.Cts.IsCancellationRequested)
                {
                    // Cancelled by the user (state already Cancelled) or the host is stopping (state stays Running).
                    return;
                }
                catch (Exception ex)
                {
                    attempt++;
                    var retry = ex is not NonRetryableJobException && attempt <= _runnerOptions.RetryLimit;
                    _logger.LogWarning(ex, "Job {JobId} attempt {Attempt} failed{Retry}", job.Id, attempt, retry ? ", retrying" : "");
                    if (!retry)
                    {
                        await _queue.TransitionAsync(job.Id, JobOperation.Fail, j =>
                        {
                            j.Attempt = attempt;
                            j.Error = ex.Message;
                        }, CancellationToken.None);
                        return;
                    }

                    var current = await _queue.GetAsync(job.Id, CancellationToken.None);
                    if (current is not { State: JobState.Running }) return;
                    checkpoint = current.Checkpoint;

                    try { await Task.Delay(RetryDelay(attempt), run.Cts.Token); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Job {JobId} runner failed unexpectedly", job.Id);
        }
        finally
        {
            _running.TryRemove(job.Id, out _);
            run.Cts.Dispose();
        }
    }

    private async Task ApplyResultAsync(long jobId, JobResult result, RunningJob run)
    {
        // Each call is a no-op when the user already moved the Job out of Running (for example, cancelled it).
        switch (result.Kind)
        {
            case JobResultKind.Succeeded:
                await _queue.TransitionAsync(jobId, JobOperation.Succeed, j => j.Error = null, CancellationToken.None);
                break;
            case JobResultKind.Paused:
                await _queue.TransitionAsync(jobId, JobOperation.Pause, cancellationToken: CancellationToken.None);
                break;
            default:
                await _queue.TransitionAsync(jobId, JobOperation.Fail, j => j.Error = result.Error ?? "Job failed.", CancellationToken.None);
                break;
        }
    }

    private TimeSpan RetryDelay(int attempt)
    {
        var factor = Math.Pow(2, Math.Min(attempt - 1, 20));
        var ticks = Math.Min(_runnerOptions.RetryBaseDelay.Ticks * factor, _runnerOptions.RetryMaxDelay.Ticks);
        return TimeSpan.FromTicks((long)Math.Max(0, ticks));
    }
}

public static class JobServiceCollectionExtensions
{
    /// <summary>Registers the Job queue and runner. Requires the database, <see cref="BackupManagerOptions"/>, and handlers to be registered.</summary>
    public static IServiceCollection AddJobEngine(this IServiceCollection services)
    {
        services.AddOptions<JobRunnerOptions>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddJobEventPublisher();
        services.AddSingleton<IJobQueue, JobQueue>();
        services.AddSingleton<JobRunner>();
        services.AddSingleton<IJobController>(sp => sp.GetRequiredService<JobRunner>());
        services.AddHostedService(sp => sp.GetRequiredService<JobRunner>());
        return services;
    }
}
