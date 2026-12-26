using BackupManager.Core.Backup;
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupManager.Tests;

public sealed class BackupJobHandlerTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-job-" + Guid.NewGuid().ToString("N"));
    private string DataDir => Path.Combine(_dir, "mount", "data");
    private ServiceProvider _sp = null!;
    private readonly FakeS3 _s3 = new();
    private readonly FakeNotifier _notifier = new();
    private readonly FakeEvents _events = new();
    private bool _mounted = true;
    private byte[]? _masterKey;
    private long _ruleId;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(DataDir);
        _sp = new ServiceCollection().AddBackupManagerDatabase(Path.Combine(_dir, "db", "test.db")).BuildServiceProvider();
        await _sp.MigrateBackupManagerDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _sp.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private async Task CreateRuleAsync(EncryptionMode mode = EncryptionMode.SseS3)
    {
        var writer = _sp.GetRequiredService<IDatabaseWriter>();
        _ruleId = await writer.WriteAsync(async (db, ct) =>
        {
            var vol = new Volume { FsUuid = "vol-1", Label = "L", LastSeenAt = DateTime.UtcNow };
            var rule = new BackupRule
            {
                Name = "docs", EncryptionMode = mode,
                Roots = [new BackupRuleRoot { Volume = vol, RelRoot = "data" }],
            };
            db.Add(rule);
            await db.SaveChangesAsync(ct);
            return rule.Id;
        });
    }

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(DataDir, name), content);

    private BackupJobHandler CreateHandler(int retryLimit = 3)
    {
        var factory = _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>();
        var writer = _sp.GetRequiredService<IDatabaseWriter>();
        var volumes = new FakeVolumes(() => _mounted ? [new VolumeInfo("vol-1", "L", Path.Combine(_dir, "mount"), false, 0, 0)] : []);
        var fs = new PhysicalScanFileSystem();
        var index = new EfFileIndexStore(factory, writer);
        var identity = new ContentIdentityProvider(_ => Task.FromResult(_masterKey));
        return new BackupJobHandler(
            factory, writer, volumes, new FileScanner(fs, index, TimeProvider.System), index, fs,
            new EfLocalIndexReader(factory, volumes, index, identity), new EfRemoteContentReader(factory, _s3, _s3),
            identity, new SyncPlanner(new SyncPlannerOptions()), _s3, _s3, new SqliteDatabaseSnapshotter(factory),
            _notifier, _events, TimeProvider.System,
            Options.Create(new JobRunnerOptions { RetryLimit = retryLimit }),
            Options.Create(new BackupJobOptions { StagingDirectory = Path.Combine(_dir, "staging") }),
            NullLogger<BackupJobHandler>.Instance);
    }

    private sealed class Ctx
    {
        public string? Checkpoint;
        public int PauseAfter = int.MaxValue;
        public int Calls;
    }

    private JobContext Context(Ctx state, int attempt = 0)
        => new(1, JobType.Backup, _ruleId, state.Checkpoint, attempt, (cp, _, _) =>
        {
            state.Checkpoint = cp;
            return Task.FromResult(++state.Calls < state.PauseAfter);
        });

    private async Task<List<ContentObject>> ContentAsync()
    {
        await using var db = await _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>().CreateDbContextAsync();
        return await db.ContentObjects.AsNoTracking().OrderBy(c => c.Sha256).ToListAsync();
    }

    [Fact]
    public async Task Happy_path_uploads_each_content_once_writes_manifest_and_database_copy()
    {
        await CreateRuleAsync();
        Write("a.txt", "hello");
        Write("b.txt", "hello");
        Write("c.txt", "world");

        var result = await CreateHandler().ExecuteAsync(Context(new Ctx()), default);

        Assert.Equal(JobResultKind.Succeeded, result.Kind);
        Assert.Equal(2, _s3.DataKeys.Count());
        var manifestKey = Assert.Single(_s3.Objects.Keys, k => k.StartsWith($"manifest/{_ruleId}/"));
        var manifest = Manifest.FromUtf8Bytes(_s3.Objects[manifestKey]);
        Assert.Equal(["vol-1/data/a.txt", "vol-1/data/b.txt", "vol-1/data/c.txt"], manifest.Entries.Keys);
        Assert.All(manifest.Entries.Values, h => Assert.Contains(_s3.Objects.Keys, k => k == ObjectNamer.ToS3Key(h)));
        Assert.Equal([1, 2], (await ContentAsync()).Select(c => c.RefCount).Order());
        Assert.StartsWith("SQLite format 3", System.Text.Encoding.ASCII.GetString(_s3.Objects["db/backup-manager.db"], 0, 15));
        Assert.Contains(_notifier.Sent, a => a.Kind == AlertKind.JobSucceeded && a.RuleName == "docs");

        // A second run finds nothing to upload, and a dry run agrees.
        var before = _s3.UploadedKeys.Count;
        await CreateHandler().ExecuteAsync(Context(new Ctx()), default);
        Assert.DoesNotContain(_s3.UploadedKeys.Skip(before), k => k.StartsWith("data/"));
        var factory = _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>();
        var index = new EfFileIndexStore(factory, _sp.GetRequiredService<IDatabaseWriter>());
        var identity = new ContentIdentityProvider(_ => Task.FromResult(_masterKey));
        var volumes = new FakeVolumes(() => [new VolumeInfo("vol-1", "L", Path.Combine(_dir, "mount"), false, 0, 0)]);
        var dry = await new DryRunService(new EfLocalIndexReader(factory, volumes, index, identity), new EfRemoteContentReader(factory, _s3, _s3),
            new SyncPlanner(new SyncPlannerOptions())).PlanAsync(_ruleId);
        Assert.Empty(dry.Uploads);
        Assert.Null(dry.SafetyStop);
    }

    [Fact]
    public async Task Removed_file_content_is_marked_not_deleted_within_grace_period()
    {
        await CreateRuleAsync();
        Write("a.txt", "one");
        Write("b.txt", "two");
        await CreateHandler().ExecuteAsync(Context(new Ctx()), default);

        File.Delete(Path.Combine(DataDir, "b.txt"));
        await CreateHandler().ExecuteAsync(Context(new Ctx()), default);

        var rows = await ContentAsync();
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, r => r.PendingDeleteAt is not null);
        Assert.Equal(2, _s3.DataKeys.Count());
    }

    [Fact]
    public async Task Unmounted_volume_is_a_safety_stop_that_fails_without_retry_and_alerts()
    {
        await CreateRuleAsync();
        Write("a.txt", "one");
        _mounted = false;

        var result = await CreateHandler().ExecuteAsync(Context(new Ctx()), default);

        Assert.Equal(JobResultKind.Failed, result.Kind);
        Assert.Contains("missing", result.Error);
        Assert.Contains(_notifier.Sent, a => a.Kind == AlertKind.SafetyStop);
        Assert.Empty(_s3.UploadedKeys);
    }

    [Fact]
    public async Task Mass_delete_is_a_safety_stop_and_deletes_nothing()
    {
        await CreateRuleAsync();
        Write("a.txt", "one");
        var writer = _sp.GetRequiredService<IDatabaseWriter>();
        await writer.WriteAsync((db, _) =>
        {
            for (var i = 0; i < 10; i++)
                db.ContentObjects.Add(new ContentObject { Sha256 = i.ToString("x").PadLeft(64, '0'), S3Key = $"data/00/{i}", PendingDeleteAt = DateTime.UtcNow.AddDays(-1) });
            return Task.CompletedTask;
        });

        var result = await CreateHandler().ExecuteAsync(Context(new Ctx()), default);

        Assert.Equal(JobResultKind.Failed, result.Kind);
        Assert.Contains(_notifier.Sent, a => a.Kind == AlertKind.SafetyStop);
        Assert.Empty(_s3.Deleted);
        Assert.Equal(10, (await ContentAsync()).Count);
    }

    [Fact]
    public async Task Interrupted_run_resumes_without_reuploading_finished_content()
    {
        await CreateRuleAsync();
        Write("a.txt", "one");
        Write("b.txt", "two");
        Write("c.txt", "three");
        _s3.FailDataUploadNumber = 2;
        var state = new Ctx();

        await Assert.ThrowsAsync<S3TransientException>(() => CreateHandler().ExecuteAsync(Context(state), default));
        Assert.Empty(_notifier.Sent); // retries remain, so no failure alert yet
        Assert.NotNull(state.Checkpoint);
        Assert.Single(_s3.DataKeys);

        _s3.FailDataUploadNumber = 0;
        var result = await CreateHandler().ExecuteAsync(Context(state, attempt: 1), default);

        Assert.Equal(JobResultKind.Succeeded, result.Kind);
        Assert.Equal(3, _s3.DataKeys.Count());
        Assert.Equal(_s3.UploadedKeys.Where(k => k.StartsWith("data/")).Count(), _s3.UploadedKeys.Where(k => k.StartsWith("data/")).Distinct().Count());
    }

    [Fact]
    public async Task Pause_stops_after_an_item_and_a_later_run_completes()
    {
        await CreateRuleAsync();
        Write("a.txt", "one");
        Write("b.txt", "two");
        var state = new Ctx { PauseAfter = 3 }; // scan checkpoint, root done, then the first hash

        var first = await CreateHandler().ExecuteAsync(Context(state), default);
        Assert.Equal(JobResultKind.Paused, first.Kind);
        Assert.Empty(_s3.UploadedKeys);

        state.PauseAfter = int.MaxValue;
        var second = await CreateHandler().ExecuteAsync(Context(state), default);
        Assert.Equal(JobResultKind.Succeeded, second.Kind);
        Assert.Equal(2, _s3.DataKeys.Count());
    }

    [Fact]
    public async Task Client_side_rule_stores_encrypted_objects_named_by_keyed_hash()
    {
        _masterKey = new byte[32];
        new Random(1).NextBytes(_masterKey);
        await CreateRuleAsync(EncryptionMode.ClientSide);
        Write("a.txt", "secret text");

        var result = await CreateHandler().ExecuteAsync(Context(new Ctx()), default);

        Assert.Equal(JobResultKind.Succeeded, result.Kind);
        var manifestKey = Assert.Single(_s3.Objects.Keys, k => k.StartsWith("manifest/"));
        var hash = Assert.Single(Manifest.FromUtf8Bytes(_s3.Objects[manifestKey]).Entries.Values);
        var plainSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("secret text"u8));
        Assert.NotEqual(plainSha, hash);
        Assert.Equal(ObjectNamer.ComputeHash(Convert.FromHexString(plainSha), _masterKey), hash);

        using var encrypted = new MemoryStream(_s3.Objects[ObjectNamer.ToS3Key(hash)]);
        using var decrypted = new MemoryStream();
        await ChunkedEncryption.DecryptAsync(encrypted, decrypted, _masterKey);
        Assert.Equal("secret text", System.Text.Encoding.UTF8.GetString(decrypted.ToArray()));
    }

    [Fact]
    public async Task Credential_error_is_not_retryable_and_alerts_the_failure()
    {
        await CreateRuleAsync();
        Write("a.txt", "one");
        _s3.CredentialFailure = true;

        var ex = await Assert.ThrowsAsync<NonRetryableJobException>(() => CreateHandler().ExecuteAsync(Context(new Ctx()), default));

        Assert.IsType<S3CredentialException>(ex.InnerException);
        Assert.Contains(_notifier.Sent, a => a.Kind == AlertKind.JobFailed && a.Body.Contains("docs"));
    }

    // ---- Fakes ----

    private sealed class FakeVolumes(Func<IReadOnlyList<VolumeInfo>> list) : IVolumeProvider
    {
        public Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default) => Task.FromResult(list());
    }

    private sealed class FakeNotifier : INotifier
    {
        public List<AlertMessage> Sent { get; } = [];

        public Task<NotificationResult> SendAsync(AlertMessage alert, CancellationToken ct = default)
        {
            Sent.Add(alert);
            return Task.FromResult(NotificationResult.Of(NotificationStatus.Sent));
        }
    }

    private sealed class FakeEvents : IJobEventPublisher
    {
        public Task PublishStateAsync(long jobId, JobState state, string? error = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishProgressAsync(long jobId, JobProgressSnapshot progress, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishLogAsync(long jobId, JobEventLevel level, string message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IJobEventSubscription Subscribe(int capacity = 1024) => throw new NotSupportedException();
    }

    private sealed class FakeS3 : IS3Uploader, IS3ObjectStore, IS3ObjectReader
    {
        public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
        public List<string> UploadedKeys { get; } = [];
        public List<string> Deleted { get; } = [];
        public int FailDataUploadNumber;
        public bool CredentialFailure;
        private int _dataUploads;

        public IEnumerable<string> DataKeys => Objects.Keys.Where(k => k.StartsWith("data/"));

        public async Task<UploadResult> UploadAsync(UploadRequest request, IProgress<long>? progress, CancellationToken ct)
        {
            if (CredentialFailure) throw new S3CredentialException("bad credentials");
            if (request.Key.StartsWith("data/") && ++_dataUploads == FailDataUploadNumber)
                throw new S3TransientException("503");
            var bytes = await File.ReadAllBytesAsync(request.FilePath, ct);
            Objects[request.Key] = bytes;
            UploadedKeys.Add(request.Key);
            progress?.Report(bytes.Length);
            return new UploadResult(request.Key, "v1", bytes.Length, false);
        }

        public Task<IReadOnlyList<S3ObjectInfo>> ListObjectsAsync(string prefix, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<S3ObjectInfo>>(Objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(o => new S3ObjectInfo(o.Key, o.Value.Length, DateTime.UtcNow)).ToList());

        public Task DeleteObjectAsync(string key, CancellationToken ct)
        {
            Objects.Remove(key);
            Deleted.Add(key);
            return Task.CompletedTask;
        }

        public Task<Stream> GetObjectAsync(string key, CancellationToken ct)
            => Objects.TryGetValue(key, out var bytes)
                ? Task.FromResult<Stream>(new MemoryStream(bytes))
                : throw new S3ObjectNotFoundException(key);
    }
}
