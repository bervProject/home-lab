using BackupManager.Core.Jobs;
using BackupManager.Core.Volumes;
using Microsoft.AspNetCore.SignalR;

namespace BackupManager.Host.Hubs;

/// <summary>Forwards <see cref="IJobEventPublisher"/> notifications to every connected hub client.</summary>
public sealed class JobsHubBroadcaster(
    IJobEventPublisher publisher, IHubContext<JobsHub> hub, ILogger<JobsHubBroadcaster> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var subscription = publisher.Subscribe();
        try
        {
            await foreach (var notification in subscription.Reader.ReadAllAsync(stoppingToken))
            {
                try { await SendAsync(notification, stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Could not push notification for Job {JobId}", notification.JobId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private Task SendAsync(JobNotification n, CancellationToken ct) => n switch
    {
        JobStateChanged s => hub.Clients.All.SendAsync(JobsHubEvents.JobUpdated, new JobUpdatedDto(s.JobId, s.At, s.State, s.Error), ct),
        JobProgressChanged p => hub.Clients.All.SendAsync(JobsHubEvents.JobProgress, new JobProgressDto(p.JobId, p.At, p.Progress), ct),
        JobLogAppended l => hub.Clients.All.SendAsync(JobsHubEvents.LogAppended, new LogAppendedDto(l.JobId, l.At, l.Level, l.Message), ct),
        _ => Task.CompletedTask,
    };
}

/// <summary>Polls <see cref="IVolumeProvider"/> and emits <c>VolumeChanged</c> when the volume set changes.</summary>
public sealed class VolumeChangePoller(
    IVolumeProvider volumes, VolumeStateCache cache, IHubContext<JobsHub> hub, ILogger<VolumeChangePoller> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? last = null;
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                var list = await volumes.ListVolumesAsync(stoppingToken);
                var key = Fingerprint(list);
                if (key != last)
                {
                    var first = last is null;
                    last = key;
                    cache.Current = list;
                    // The first poll only seeds the cache. Clients get it through the connect snapshot.
                    if (!first) await hub.Clients.All.SendAsync(JobsHubEvents.VolumeChanged, list, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Volume poll failed");
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>Identity of the set. Free space is excluded so ordinary writes do not cause events.</summary>
    internal static string Fingerprint(IReadOnlyList<VolumeInfo> list) => string.Join('|',
        list.OrderBy(v => v.FsUuid, StringComparer.Ordinal).ThenBy(v => v.MountPath, StringComparer.Ordinal)
            .Select(v => $"{v.FsUuid};{v.Label};{v.MountPath};{v.IsExternal};{v.TotalBytes}"));
}
