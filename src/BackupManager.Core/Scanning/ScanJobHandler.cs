using System.Text.Json;
using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using BackupManager.Core.Volumes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackupManager.Core.Scanning;

/// <summary>
/// What a scan Job scans and where it stopped. Stored as <c>Job.Checkpoint</c> JSON. The API writes the request part when
/// it enqueues the Job, and the handler adds <see cref="Resume"/> after each directory (Requirement 2.7).
/// </summary>
/// <param name="VolumeId">Volume row.</param>
/// <param name="FsUuid">Volume identifier, used to find the current mount path.</param>
/// <param name="RelRoot">Scan root relative to the volume root, forward slashes. Empty means the whole volume.</param>
public sealed record ScanJobPayload(long VolumeId, string FsUuid, string RelRoot, ScanCheckpoint? Resume = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static ScanJobPayload? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<ScanJobPayload>(json, Json); }
        catch (JsonException) { return null; }
    }
}

/// <summary>Runs a scan Job for one volume folder: walks it and keeps the file index current (Requirements 2.1 to 2.7).</summary>
public sealed class ScanJobHandler(
    FileScanner scanner,
    IVolumeProvider volumes,
    IJobEventPublisher events) : IJobHandler
{
    private const int MaxLoggedWarnings = 50;

    public JobType Type => JobType.Scan;

    public async Task<JobResult> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        var payload = ScanJobPayload.TryParse(context.Checkpoint);
        if (payload is null) return JobResult.Failed("The scan Job has no scan request.");

        var volume = (await volumes.ListVolumesAsync(cancellationToken))
            .FirstOrDefault(v => string.Equals(v.FsUuid, payload.FsUuid, StringComparison.OrdinalIgnoreCase)
                                 && !string.IsNullOrEmpty(v.MountPath));
        if (volume is null) return JobResult.Failed($"Volume {payload.FsUuid} is not mounted.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pauseRequested = false;
        var directories = 0;
        var current = payload;

        var result = await scanner.ScanAsync(new ScanRequest
        {
            VolumeId = payload.VolumeId,
            VolumeRootPath = volume.MountPath,
            RelRoot = payload.RelRoot,
            Resume = payload.Resume,
            OnCheckpoint = async (checkpoint, ct) =>
            {
                current = payload with { Resume = checkpoint };
                directories++;
                var progress = new JobProgressSnapshot(0, null, directories, null, checkpoint.LastCompletedDirectory, 0, null);
                if (!await context.CompleteItemAsync(current.ToJson(), progress.ToJson(), ct))
                {
                    pauseRequested = true;
                    await linked.CancelAsync();
                }
            },
        }, linked.Token);

        if (result.RootMissing) return JobResult.Failed($"Scan root is missing: {payload.RelRoot}");

        if (!result.Completed)
        {
            if (pauseRequested) return JobResult.Paused;
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The scan stopped before it finished.");
        }

        foreach (var warning in result.Warnings.Take(MaxLoggedWarnings))
            await events.PublishLogAsync(context.JobId, JobEventLevel.Warning, $"{warning.RelPath}: {warning.Message}", CancellationToken.None);
        if (result.Warnings.Count > MaxLoggedWarnings)
            await events.PublishLogAsync(context.JobId, JobEventLevel.Warning,
                $"{result.Warnings.Count - MaxLoggedWarnings} more warning(s) not shown.", CancellationToken.None);
        await events.PublishLogAsync(context.JobId, JobEventLevel.Information,
            $"Scan finished: {result.FilesIndexed} file(s) indexed, {result.FilesHashed} hashed, {result.MarkedDeleted} marked deleted.",
            CancellationToken.None);
        return JobResult.Succeeded;
    }
}

public static class ScanJobServiceCollectionExtensions
{
    /// <summary>Registers the scan Job handler. Requires the job engine and <see cref="IVolumeProvider"/>.</summary>
    public static IServiceCollection AddScanJobHandler(this IServiceCollection services)
    {
        services.AddFileScanner();
        services.TryAddSingleton<DuplicateAnalyzer>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, ScanJobHandler>());
        return services;
    }
}
