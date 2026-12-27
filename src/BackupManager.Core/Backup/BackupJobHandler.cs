using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using BackupManager.Core.Configuration;
using BackupManager.Core.Data;
using BackupManager.Core.Encryption;
using BackupManager.Core.Jobs;
using BackupManager.Core.Notifications;
using BackupManager.Core.Planning;
using BackupManager.Core.Scanning;
using BackupManager.Core.Storage;
using BackupManager.Core.Volumes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupManager.Core.Backup;

public sealed class BackupJobOptions
{
    /// <summary>Where encrypted copies, Manifests, and the database copy are staged before upload.</summary>
    public string StagingDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "backup-manager");

    /// <summary>Key of the database copy. The bucket is versioned, so older copies stay recoverable (Requirement 14.5).</summary>
    public string DatabaseBackupKey { get; set; } = "db/backup-manager.db";
}

/// <summary>Resume point of a backup Job. Stored as <c>Job.Checkpoint</c> JSON.</summary>
/// <param name="Phase">Scan, Hash, or Upload. Every phase after Scan restarts from durable state (index and ContentObject rows).</param>
public sealed record BackupCheckpoint(string Phase, int RootIndex = 0, DateTime? ScanStartedUtc = null, string? LastDirectory = null)
{
    public const string Scan = "Scan", Hash = "Hash", Upload = "Upload";

    public string ToJson() => JsonSerializer.Serialize(this);

    public static BackupCheckpoint Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new BackupCheckpoint(Scan);
        try { return JsonSerializer.Deserialize<BackupCheckpoint>(json) ?? new BackupCheckpoint(Scan); }
        catch (JsonException) { return new BackupCheckpoint(Scan); }
    }
}

/// <summary>
/// Runs a Backup_Rule: scan, hash, plan, upload, Manifest, bookkeeping, staged deletes, then a copy of the database.
/// Resumable: the scan resumes from its checkpoint, and later phases recompute their work from the index and the
/// ContentObject table, so content that was already uploaded is never uploaded again.
/// Requirements 5.4, 12.3, 12.4, 12.5, 14.5.
/// </summary>
public sealed class BackupJobHandler : IJobHandler
{
    private readonly IDbContextFactory<BackupDbContext> _factory;
    private readonly IDatabaseWriter _writer;
    private readonly IVolumeProvider _volumes;
    private readonly FileScanner _scanner;
    private readonly IFileIndexStore _index;
    private readonly IScanFileSystem _fs;
    private readonly EfLocalIndexReader _local;
    private readonly IRemoteContentReader _remote;
    private readonly ContentIdentityProvider _identityProvider;
    private readonly SyncPlanner _planner;
    private readonly IS3Uploader _uploader;
    private readonly IS3ObjectStore _objects;
    private readonly IDatabaseSnapshotter _snapshotter;
    private readonly INotifier _notifier;
    private readonly IJobEventPublisher _events;
    private readonly TimeProvider _clock;
    private readonly JobRunnerOptions _runnerOptions;
    private readonly BackupJobOptions _options;
    private readonly ILogger<BackupJobHandler> _logger;
    private readonly Settings.ISettingsStore? _settings;

    /// <summary>Setting key set by the API when the user confirms a mass delete for the rule's next run. One-shot.</summary>
    public static string MassDeleteConfirmationKey(long ruleId) => $"backup.massDeleteConfirmed.{ruleId}";

    public BackupJobHandler(
        IDbContextFactory<BackupDbContext> factory, IDatabaseWriter writer, IVolumeProvider volumes, FileScanner scanner,
        IFileIndexStore index, IScanFileSystem fs, EfLocalIndexReader local, IRemoteContentReader remote,
        ContentIdentityProvider identityProvider, SyncPlanner planner, IS3Uploader uploader, IS3ObjectStore objects,
        IDatabaseSnapshotter snapshotter, INotifier notifier, IJobEventPublisher events, TimeProvider clock,
        IOptions<JobRunnerOptions> runnerOptions, IOptions<BackupJobOptions> options, ILogger<BackupJobHandler> logger,
        Settings.ISettingsStore? settings = null)
    {
        _factory = factory; _writer = writer; _volumes = volumes; _scanner = scanner; _index = index; _fs = fs;
        _local = local; _remote = remote; _identityProvider = identityProvider; _planner = planner; _uploader = uploader;
        _objects = objects; _snapshotter = snapshotter; _notifier = notifier; _events = events; _clock = clock;
        _runnerOptions = runnerOptions.Value; _options = options.Value; _logger = logger; _settings = settings;
    }

    public JobType Type => JobType.Backup;

    private sealed class RunState
    {
        public int Uploaded, Referenced, Deleted, Marked, Warnings;
        public long UploadedBytes;
        public readonly ConcurrentQueue<string> PendingWarnings = new();
        public void Warn(string message) { Interlocked.Increment(ref Warnings); PendingWarnings.Enqueue(message); }
    }

    public async Task<JobResult> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        if (context.RuleId is not { } ruleId)
            return JobResult.Failed("Backup Job has no Backup_Rule.");

        var ruleName = $"#{ruleId}";
        try
        {
            BackupRule? rule;
            await using (var db = await _factory.CreateDbContextAsync(cancellationToken))
                rule = await db.BackupRules.AsNoTracking().FirstOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
            if (rule is null) return JobResult.Failed($"Backup rule {ruleId} no longer exists.");
            ruleName = rule.Name;
            return await RunAsync(context, rule, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (S3CredentialException ex)
        {
            await AlertFailureAsync(ruleName, ex.Message);
            throw new NonRetryableJobException(ex.Message, ex);
        }
        catch (NonRetryableJobException ex)
        {
            await AlertFailureAsync(ruleName, ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            // Alert once the retries are used up, not on every attempt.
            if (context.Attempt >= _runnerOptions.RetryLimit) await AlertFailureAsync(ruleName, ex.Message);
            throw;
        }
    }

    private async Task<JobResult> RunAsync(JobContext ctx, BackupRule rule, CancellationToken ct)
    {
        var state = new RunState();
        var cp = BackupCheckpoint.Parse(ctx.Checkpoint);
        var identity = await _identityProvider.ForRuleAsync(rule, ct);

        var discovered = await _volumes.ListVolumesAsync(ct);
        var now = _clock.GetUtcNow().UtcDateTime;
        await _writer.WriteAsync<object?>(async (db, token) => { await VolumeRegistry.SyncAsync(db, discovered, now, token); return null; }, ct);
        var resolution = await _local.ResolveAsync(rule.Id, discovered, ct)
            ?? throw new NonRetryableJobException($"Backup rule {rule.Id} no longer exists.");

        // Safety_Stop: a missing root must never look like "all files deleted" (Requirement 5.8).
        if (resolution.MissingRoots.Count > 0)
            return await StopAsync(ctx, rule, _planner.Plan([], [], resolution.MissingRoots).SafetyStop!, ct);

        // ---- Scan ----
        if (cp.Phase == BackupCheckpoint.Scan)
        {
            var scanTracker = new JobProgressTracker(_clock);
            var directories = 0;
            for (var i = cp.RootIndex; i < resolution.Roots.Count; i++)
            {
                var rootIndex = i;
                var root = resolution.Roots[i];
                var resume = i == cp.RootIndex && cp.ScanStartedUtc is { } started && cp.LastDirectory is not null
                    ? new ScanCheckpoint(started, cp.LastDirectory) : null;

                using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pauseRequested = false;
                var result = await _scanner.ScanAsync(new ScanRequest
                {
                    VolumeId = root.VolumeId,
                    VolumeRootPath = root.MountPath!,
                    RelRoot = root.RelRoot,
                    Excludes = rule.Excludes,
                    SkipVcs = rule.SkipVcs,
                    RespectIgnoreFiles = rule.RespectIgnoreFiles,
                    Resume = resume,
                    OnWarning = w => state.Warn($"{w.RelPath}: {w.Message}"),
                    OnCheckpoint = async (sc, token) =>
                    {
                        var next = new BackupCheckpoint(BackupCheckpoint.Scan, rootIndex, sc.ScanStartedUtc, sc.LastCompletedDirectory);
                        var progress = scanTracker.Update(0, ++directories, "Scanning " + sc.LastCompletedDirectory);
                        if (!await ctx.CompleteItemAsync(next.ToJson(), progress.ToJson(), token))
                        {
                            pauseRequested = true;
                            scanCts.Cancel();
                        }
                    },
                }, scanCts.Token);
                await FlushWarningsAsync(ctx, state, ct);

                if (result.RootMissing)
                    return await StopAsync(ctx, rule, new SafetyStop(SafetyStopKind.MissingRoot,
                        $"Backup rule root missing or unreadable: {root.Display}"), ct);
                if (!result.Completed)
                {
                    if (pauseRequested) return JobResult.Paused;
                    ct.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("The scan stopped before it finished.");
                }

                cp = new BackupCheckpoint(BackupCheckpoint.Scan, i + 1);
                if (!await ctx.CompleteItemAsync(cp.ToJson(), null, ct)) return JobResult.Paused;
            }
            cp = new BackupCheckpoint(BackupCheckpoint.Hash);
        }

        // ---- Hash: every file needs a full SHA-256 as its identity ----
        var unhashed = await _local.LoadUnhashedAsync(resolution, ct);
        if (unhashed.Count > 0)
        {
            var tracker = new JobProgressTracker(_clock, unhashed.Sum(u => u.Entry.Size), unhashed.Count);
            long bytes = 0;
            var done = 0;
            foreach (var (root, entry) in unhashed)
            {
                ct.ThrowIfCancellationRequested();
                var abs = Path.Combine(root.MountPath!, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    var (sha, length) = await HashFileAsync(abs, ct);
                    if (length != entry.Size)
                        state.Warn($"{entry.RelPath}: file changed since the scan and was skipped. It is picked up by the next run.");
                    else
                    {
                        var updated = FileIndexPaths.Clone(entry);
                        updated.Sha256 = sha;
                        await _index.UpsertAsync(root.VolumeId, [updated], ct);
                        bytes += length;
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    state.Warn($"{entry.RelPath}: file could not be read: {ex.Message}");
                }
                done++;
                var progress = tracker.Update(bytes, done, entry.RelPath);
                if (!await ctx.CompleteItemAsync(new BackupCheckpoint(BackupCheckpoint.Hash).ToJson(), progress.ToJson(), ct))
                {
                    await FlushWarningsAsync(ctx, state, ct);
                    return JobResult.Paused;
                }
            }
            await FlushWarningsAsync(ctx, state, ct);
        }

        // ---- Plan ----
        var snapshot = await _local.LoadSnapshotAsync(resolution, identity, ct);
        var remote = await _remote.ListContentAsync(rule.Id, ct);
        var others = await _remote.ListOtherReferencedHashesAsync(rule.Id, ct);
        var confirmKey = MassDeleteConfirmationKey(rule.Id);
        var massDeleteConfirmed = _settings is not null && await _settings.GetAsync(confirmKey, ct) == "1";
        var plan = _planner.Plan(snapshot.Files, remote, [], others, massDeleteConfirmed);
        if (massDeleteConfirmed) await _settings!.RemoveAsync(confirmKey, ct);
        if (plan.SafetyStop is { } stop) return await StopAsync(ctx, rule, stop, ct);

        await LogAsync(ctx, JobEventLevel.Information,
            $"Plan: {plan.Uploads.Count} upload(s), {plan.ReferenceOnly.Count} existing, {plan.MarkForDeletion.Count} to mark, {plan.Deletes.Count} to delete.", ct);

        // ---- Upload ----
        var available = new HashSet<string>(remote.Select(r => r.ContentHash), StringComparer.Ordinal);
        var uploadTracker = new JobProgressTracker(_clock, plan.Uploads.Sum(u => snapshot.Sources[u.SourcePath].Size), plan.Uploads.Count);
        long uploadedBytes = 0;
        var uploadsDone = 0;
        foreach (var upload in plan.Uploads)
        {
            ct.ThrowIfCancellationRequested();
            var source = snapshot.Sources[upload.SourcePath];
            if (!IsUnchanged(source))
            {
                state.Warn($"{upload.SourcePath}: file changed since it was hashed and was not uploaded. It is picked up by the next run.");
                continue;
            }

            var baseBytes = uploadedBytes;
            var progress = new InlineProgress(v => _ = _events.PublishProgressAsync(ctx.JobId,
                uploadTracker.Update(baseBytes + v, uploadsDone, upload.SourcePath), CancellationToken.None));
            var result = await UploadContentAsync(upload.ContentHash, source, identity, progress, ct);

            await _writer.WriteAsync(async (db, token) =>
            {
                var row = await db.ContentObjects.FirstOrDefaultAsync(c => c.Sha256 == upload.ContentHash, token);
                if (row is null) db.ContentObjects.Add(row = new ContentObject { Sha256 = upload.ContentHash });
                row.S3Key = result.Key;
                row.Size = source.Size;
                row.StorageClass = "STANDARD";
                row.VersionId = result.VersionId;
                row.UploadedAt = _clock.GetUtcNow().UtcDateTime;
                row.PendingDeleteAt = null;
            }, ct);

            available.Add(upload.ContentHash);
            state.Uploaded++;
            state.UploadedBytes += source.Size;
            uploadedBytes += source.Size;
            uploadsDone++;
            var snap = uploadTracker.Update(uploadedBytes, uploadsDone, upload.SourcePath);
            if (!await ctx.CompleteItemAsync(new BackupCheckpoint(BackupCheckpoint.Upload).ToJson(), snap.ToJson(), ct))
            {
                await FlushWarningsAsync(ctx, state, ct);
                return JobResult.Paused;
            }
        }
        state.Referenced = plan.ReferenceOnly.Count;

        // ---- Manifest: only entries whose content is in S3 ----
        var manifest = new Manifest(plan.Manifest.Entries.Where(kv => available.Contains(kv.Value)));
        var dropped = plan.Manifest.Count - manifest.Count;
        if (dropped > 0) state.Warn($"{dropped} file(s) are not in the Manifest because their content was not uploaded.");
        var manifestKey = ManifestKeys.ForSnapshot(rule.Id, _clock.GetUtcNow().UtcDateTime);
        await UploadBytesAsync($"manifest:{rule.Id}:{manifestKey}", manifestKey, manifest.ToUtf8Bytes(), ct);

        // ---- Bookkeeping: reference counts and deletion marks ----
        var counts = manifest.Entries.Values.GroupBy(h => h, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var marks = plan.MarkForDeletion.ToDictionary(m => m.ContentHash, m => m.PendingDeleteAt!.Value.UtcDateTime, StringComparer.Ordinal);
        var clears = plan.ClearMarks.ToHashSet(StringComparer.Ordinal);
        await _writer.WriteAsync(async (db, token) =>
        {
            foreach (var row in await db.ContentObjects.ToListAsync(token))
            {
                if (counts.TryGetValue(row.Sha256, out var count)) row.RefCount = count;
                if (marks.TryGetValue(row.Sha256, out var at)) { row.PendingDeleteAt = at; row.RefCount = 0; }
                else if (clears.Contains(row.Sha256) || counts.ContainsKey(row.Sha256)) row.PendingDeleteAt = null;
            }
        }, ct);
        state.Marked = marks.Count;

        // ---- Staged deletes, after the Manifest is durable ----
        var deletes = plan.Deletes;
        if (deletes.Count > 0)
        {
            // Another rule may have started referencing the content since the plan was made.
            var latestOthers = (await _remote.ListOtherReferencedHashesAsync(rule.Id, ct)).ToHashSet(StringComparer.Ordinal);
            deletes = deletes.Where(h => !latestOthers.Contains(h) && !counts.ContainsKey(h)).ToList();
        }
        foreach (var hash in deletes)
        {
            ct.ThrowIfCancellationRequested();
            var key = await _writer.WriteAsync(async (db, token) =>
                (await db.ContentObjects.AsNoTracking().FirstOrDefaultAsync(c => c.Sha256 == hash, token))?.S3Key, ct);
            if (key is null) continue;
            await _objects.DeleteObjectAsync(key, ct);
            await _writer.WriteAsync(async (db, token) =>
            {
                var row = await db.ContentObjects.FirstOrDefaultAsync(c => c.Sha256 == hash, token);
                if (row is not null) db.ContentObjects.Remove(row);
            }, ct);
            state.Deleted++;
        }

        await FlushWarningsAsync(ctx, state, ct);

        // ---- Database copy, so the Manifest index can be rebuilt on a new machine (Requirement 14.5) ----
        await BackupDatabaseAsync(ct);

        var summary = $"Uploaded {state.Uploaded} new object(s) ({FormatBytes(state.UploadedBytes)}), " +
                      $"{state.Referenced} already in S3, {state.Marked} marked for deletion, {state.Deleted} deleted, {state.Warnings} warning(s).";
        await LogAsync(ctx, JobEventLevel.Information, summary, ct);
        await _notifier.SendAsync(AlertMessage.JobSucceeded(rule.Name, summary), CancellationToken.None);
        return JobResult.Succeeded;
    }

    // ---- Helpers ----

    private async Task<JobResult> StopAsync(JobContext ctx, BackupRule rule, SafetyStop stop, CancellationToken ct)
    {
        await LogAsync(ctx, JobEventLevel.Error, $"Safety stop ({stop.Kind}): {stop.Message}", ct);
        await _notifier.SendAsync(AlertMessage.SafetyStop(rule.Name, stop.Message), CancellationToken.None);
        return JobResult.Failed(stop.Message);
    }

    private Task AlertFailureAsync(string ruleName, string error)
        => _notifier.SendAsync(AlertMessage.JobFailed(ruleName, error), CancellationToken.None);

    private bool IsUnchanged(LocalSource source)
    {
        var info = new FileInfo(source.AbsolutePath);
        return info.Exists && info.Length == source.Size
            && Math.Abs((info.LastWriteTimeUtc - source.MTimeUtc).TotalSeconds) < 2;
    }

    private async Task<UploadResult> UploadContentAsync(string contentHash, LocalSource source, ContentIdentity identity, IProgress<long> progress, CancellationToken ct)
    {
        var key = ObjectNamer.ToS3Key(contentHash);
        if (!identity.IsClientSide)
            return await _uploader.UploadAsync(new UploadRequest(contentHash, key, source.AbsolutePath), progress, ct);

        // Each encryption uses a fresh file key, so an old multipart session cannot be continued with new bytes.
        var temp = StagingPath(".enc");
        try
        {
            await using (var input = new FileStream(source.AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await ChunkedEncryption.EncryptAsync(input, output, identity.MasterKey!, ct: ct);
            return await _uploader.UploadAsync(new UploadRequest($"{contentHash}#{Guid.NewGuid():N}", key, temp), progress, ct);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private async Task UploadBytesAsync(string sessionKey, string key, byte[] content, CancellationToken ct)
    {
        var temp = StagingPath(".tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, content, ct);
            await _uploader.UploadAsync(new UploadRequest(sessionKey, key, temp), null, ct);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private async Task BackupDatabaseAsync(CancellationToken ct)
    {
        var temp = StagingPath(".db");
        try
        {
            await _snapshotter.CreateCopyAsync(temp, ct);
            string sha;
            await using (var stream = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
                sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            await _uploader.UploadAsync(new UploadRequest($"database:{sha}", _options.DatabaseBackupKey, temp), null, ct);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private string StagingPath(string extension)
    {
        Directory.CreateDirectory(_options.StagingDirectory);
        return Path.Combine(_options.StagingDirectory, Guid.NewGuid().ToString("N") + extension);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task<(string Sha, long Length)> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = _fs.OpenRead(path);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = await stream.ReadAsync(buffer, ct)) > 0)
        {
            sha.AppendData(buffer, 0, n);
            total += n;
        }
        return (Convert.ToHexStringLower(sha.GetHashAndReset()), total);
    }

    private async Task FlushWarningsAsync(JobContext ctx, RunState state, CancellationToken ct)
    {
        var logged = 0;
        while (state.PendingWarnings.TryDequeue(out var message))
        {
            if (logged++ < 50) await LogAsync(ctx, JobEventLevel.Warning, message, ct);
        }
        if (logged > 50) await LogAsync(ctx, JobEventLevel.Warning, $"{logged - 50} more warning(s) not shown.", ct);
    }

    private Task LogAsync(JobContext ctx, JobEventLevel level, string message, CancellationToken ct)
    {
        _logger.Log(level switch
        {
            JobEventLevel.Error => LogLevel.Error,
            JobEventLevel.Warning => LogLevel.Warning,
            _ => LogLevel.Information,
        }, "Job {JobId}: {Message}", ctx.JobId, message);
        return _events.PublishLogAsync(ctx.JobId, level, message, ct);
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:0.#} {units[i]}";
    }

    private sealed class InlineProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}

public static class BackupJobServiceCollectionExtensions
{
    /// <summary>
    /// Registers the backup Job handler, the EF-backed <see cref="ILocalIndexReader"/> and <see cref="IRemoteContentReader"/>
    /// (so <see cref="DryRunService"/> works), and the scanner. The caller must also register: the database, <see cref="IVolumeProvider"/>,
    /// <see cref="IS3Uploader"/>, <see cref="IS3ObjectStore"/>, <see cref="IS3ObjectReader"/>, <see cref="INotifier"/>, <see cref="MasterKeyService"/>,
    /// <see cref="IJobEventPublisher"/>, and <see cref="BackupManagerOptions"/>.
    /// </summary>
    public static IServiceCollection AddBackupJobHandler(this IServiceCollection services)
    {
        services.AddOptions<BackupJobOptions>();
        services.AddOptions<JobRunnerOptions>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddFileScanner();
        services.TryAddSingleton<SyncPlanner>(sp => new SyncPlanner(
            new SyncPlannerOptions { GracePeriod = sp.GetRequiredService<IOptions<BackupManagerOptions>>().Value.GracePeriod },
            sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(sp => new ContentIdentityProvider(ct => sp.GetRequiredService<MasterKeyService>().GetAsync(ct)));
        services.TryAddSingleton<IDatabaseSnapshotter, SqliteDatabaseSnapshotter>();
        services.TryAddSingleton<EfLocalIndexReader>();
        services.TryAddSingleton<ILocalIndexReader>(sp => sp.GetRequiredService<EfLocalIndexReader>());
        services.TryAddSingleton<IRemoteContentReader, EfRemoteContentReader>();
        services.TryAddSingleton<DryRunService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, BackupJobHandler>());
        return services;
    }
}
