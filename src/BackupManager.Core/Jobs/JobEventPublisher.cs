using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using BackupManager.Core.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace BackupManager.Core.Jobs;

/// <summary>Base type of everything the publisher emits on the in-process channel.</summary>
public abstract record JobNotification(long JobId, DateTime At);

/// <summary>A Job changed state (SignalR <c>JobUpdated</c>).</summary>
public sealed record JobStateChanged(long JobId, DateTime At, JobState State, string? Error = null) : JobNotification(JobId, At);

/// <summary>Live progress of a Job (SignalR <c>JobProgress</c>).</summary>
public sealed record JobProgressChanged(long JobId, DateTime At, JobProgressSnapshot Progress) : JobNotification(JobId, At);

/// <summary>A log line for a Job (SignalR <c>LogAppended</c>).</summary>
public sealed record JobLogAppended(long JobId, DateTime At, JobEventLevel Level, string Message) : JobNotification(JobId, At);

/// <summary>
/// Progress of a Job: bytes, files, current file, transfer rate, and ETA (Requirement 11.2).
/// Serialized as JSON into <c>Job.Progress</c>.
/// </summary>
public sealed record JobProgressSnapshot(
    long BytesDone,
    long? BytesTotal,
    int FilesDone,
    int? FilesTotal,
    string? CurrentFile,
    double BytesPerSecond,
    TimeSpan? Eta)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Parses <paramref name="json"/>. Returns null when it is empty or not a progress snapshot.</summary>
    public static JobProgressSnapshot? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<JobProgressSnapshot>(json, Json); }
        catch (JsonException) { return null; }
    }
}

/// <summary>A live subscription to the notification channel. Dispose to unsubscribe.</summary>
public interface IJobEventSubscription : IDisposable
{
    ChannelReader<JobNotification> Reader { get; }
}

/// <summary>
/// Publishes Job state changes, progress, and log entries to in-process subscribers and persists
/// <see cref="JobEvent"/> rows for state changes and log entries (Requirements 11.2, 11.3).
/// Progress is broadcast only. Its latest value is stored in <c>Job.Progress</c> by the checkpoint write.
/// </summary>
public interface IJobEventPublisher
{
    Task PublishStateAsync(long jobId, JobState state, string? error = null, CancellationToken cancellationToken = default);
    Task PublishProgressAsync(long jobId, JobProgressSnapshot progress, CancellationToken cancellationToken = default);
    Task PublishLogAsync(long jobId, JobEventLevel level, string message, CancellationToken cancellationToken = default);

    /// <summary>Opens a channel that receives every notification published after this call.</summary>
    IJobEventSubscription Subscribe(int capacity = 1024);
}

public sealed class JobEventPublisher(IDatabaseWriter writer, TimeProvider clock, ILogger<JobEventPublisher> logger) : IJobEventPublisher
{
    private sealed class Subscription(JobEventPublisher owner, Channel<JobNotification> channel) : IJobEventSubscription
    {
        public ChannelReader<JobNotification> Reader => channel.Reader;
        public ChannelWriter<JobNotification> Writer => channel.Writer;

        public void Dispose()
        {
            owner._subscribers.TryRemove(this, out _);
            channel.Writer.TryComplete();
        }
    }

    private readonly ConcurrentDictionary<Subscription, byte> _subscribers = new();

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public IJobEventSubscription Subscribe(int capacity = 1024)
    {
        // A slow subscriber loses its oldest notifications. It can resync from a state snapshot (Requirement 11.6).
        var channel = Channel.CreateBounded<JobNotification>(new BoundedChannelOptions(Math.Max(1, capacity))
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        var subscription = new Subscription(this, channel);
        _subscribers[subscription] = 0;
        return subscription;
    }

    public async Task PublishStateAsync(long jobId, JobState state, string? error = null, CancellationToken cancellationToken = default)
    {
        var at = Now;
        var message = error is null ? $"State changed to {state}." : $"State changed to {state}: {error}";
        var level = state == JobState.Failed ? JobEventLevel.Error : JobEventLevel.Information;
        await PersistAsync(jobId, at, level, message, cancellationToken);
        Broadcast(new JobStateChanged(jobId, at, state, error));
    }

    public Task PublishProgressAsync(long jobId, JobProgressSnapshot progress, CancellationToken cancellationToken = default)
    {
        Broadcast(new JobProgressChanged(jobId, Now, progress));
        return Task.CompletedTask;
    }

    public async Task PublishLogAsync(long jobId, JobEventLevel level, string message, CancellationToken cancellationToken = default)
    {
        var at = Now;
        await PersistAsync(jobId, at, level, message, cancellationToken);
        Broadcast(new JobLogAppended(jobId, at, level, message));
    }

    private async Task PersistAsync(long jobId, DateTime at, JobEventLevel level, string message, CancellationToken cancellationToken)
    {
        try
        {
            await writer.WriteAsync((db, _) =>
            {
                db.JobEvents.Add(new JobEvent { JobId = jobId, At = at, Level = level, Message = message });
                return Task.CompletedTask;
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Event history must never fail the Job. Subscribers still get the notification.
            logger.LogWarning(ex, "Could not persist event for Job {JobId}", jobId);
        }
    }

    private void Broadcast(JobNotification notification)
    {
        foreach (var subscription in _subscribers.Keys) subscription.Writer.TryWrite(notification);
    }
}

/// <summary>
/// Computes a smoothed transfer rate and ETA for a Job. Not thread-safe: use one instance per Job run and
/// call <see cref="Update"/> from the handler.
/// </summary>
public sealed class JobProgressTracker(TimeProvider clock, long? bytesTotal = null, int? filesTotal = null, double smoothing = 0.3)
{
    private long _lastBytes;
    private long? _lastTicks;
    private double _rate;

    public JobProgressSnapshot Update(long bytesDone, int filesDone, string? currentFile)
    {
        var now = clock.GetTimestamp();
        if (_lastTicks is { } last)
        {
            var seconds = clock.GetElapsedTime(last, now).TotalSeconds;
            if (seconds > 0)
            {
                var instant = Math.Max(0, bytesDone - _lastBytes) / seconds;
                _rate = _rate == 0 ? instant : smoothing * instant + (1 - smoothing) * _rate;
            }
        }
        _lastTicks = now;
        _lastBytes = bytesDone;

        TimeSpan? eta = null;
        if (bytesTotal is { } total && _rate > 0)
            eta = TimeSpan.FromSeconds(Math.Max(0, total - bytesDone) / _rate);

        return new JobProgressSnapshot(bytesDone, bytesTotal, filesDone, filesTotal, currentFile, _rate, eta);
    }
}

public static class JobEventPublisherServiceCollectionExtensions
{
    public static IServiceCollection AddJobEventPublisher(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IJobEventPublisher, JobEventPublisher>();
        return services;
    }
}
