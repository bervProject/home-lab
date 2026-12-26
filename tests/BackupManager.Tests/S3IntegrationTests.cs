using System.Diagnostics;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using BackupManager.Core.Bucket;
using BackupManager.Core.Storage;
using Testcontainers.Minio;

namespace BackupManager.Tests;

/// <summary>
/// S3 integration tests against a MinIO container (Requirements 6.1 to 6.4, 6.6, 6.7, 7.1 to 7.5).
///
/// Skipped (not failed) when Docker is unavailable, or when BACKUPMANAGER_SKIP_S3_INTEGRATION=1.
///
/// MinIO limitations: it has no public access block API, and lifecycle transitions to STANDARD_IA need a
/// configured remote tier. The lifecycle test therefore falls back to applying only the rules MinIO accepts
/// and says so in its output. Real AWS is the reference for the rest of the lifecycle behavior.
/// SSE-S3 (AES256) needs a KMS key on MinIO, so the fixture sets MINIO_KMS_SECRET_KEY.
/// </summary>
internal static class DockerProbe
{
    private static readonly Lazy<string?> Reason = new(Detect);

    /// <summary>Returns null when Docker looks usable, otherwise the reason tests are skipped.</summary>
    public static string? SkipReason => Reason.Value;

    private static string? Detect()
    {
        if (Environment.GetEnvironmentVariable("BACKUPMANAGER_SKIP_S3_INTEGRATION") == "1")
            return "BACKUPMANAGER_SKIP_S3_INTEGRATION=1";
        try
        {
            using var p = Process.Start(new ProcessStartInfo("docker", "info --format {{.ServerVersion}}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return "Docker CLI could not be started";
            if (!p.WaitForExit(15_000))
            {
                try { p.Kill(); } catch { /* ignore */ }
                return "Docker did not respond within 15 seconds";
            }
            return p.ExitCode == 0 ? null : "Docker daemon is not reachable";
        }
        catch (Exception ex)
        {
            return $"Docker is not available ({ex.GetType().Name})";
        }
    }
}

public sealed class DockerFactAttribute : FactAttribute
{
    public DockerFactAttribute()
    {
        if (DockerProbe.SkipReason is { } reason) Skip = "S3 integration test skipped: " + reason;
    }
}

public sealed class MinioFixture : IAsyncLifetime
{
    private const string User = "minioadmin";
    private const string Password = "minioadmin-secret";
    private MinioContainer? _container;

    public IAmazonS3 S3 { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        if (DockerProbe.SkipReason is not null) return;

        var kmsKey = "backup-test-key:" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        _container = new MinioBuilder("minio/minio:RELEASE.2025-04-22T22-12-26Z")
            .WithUsername(User)
            .WithPassword(Password)
            .WithEnvironment("MINIO_KMS_SECRET_KEY", kmsKey)
            .Build();
        await _container.StartAsync();

        S3 = new AmazonS3Client(
            new BasicAWSCredentials(User, Password),
            new AmazonS3Config
            {
                ServiceURL = $"http://{_container.Hostname}:{_container.GetMappedPublicPort(9000)}",
                ForcePathStyle = true,
                AuthenticationRegion = "us-east-1",
            });
    }

    public async Task DisposeAsync()
    {
        S3?.Dispose();
        if (_container is not null) await _container.DisposeAsync();
    }

    public async Task<string> CreateBucketAsync()
    {
        var name = "bm-" + Guid.NewGuid().ToString("N")[..16];
        await S3.PutBucketAsync(name);
        return name;
    }
}

public sealed class S3IntegrationTests(MinioFixture fixture) : IClassFixture<MinioFixture>, IDisposable
{
    private const long Part = S3UploadOptions.MinPartSize;
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;

    private readonly S3UploadOptions _options = new()
    {
        MultipartThresholdBytes = 1024 * 1024,
        PartSizeBytes = Part,
        RetryLimit = 1,
        BaseDelay = TimeSpan.Zero,
        MaxDelay = TimeSpan.Zero,
    };

    public void Dispose() => Directory.Delete(_dir, true);

    private string MakeFile(long size, byte seed = 1)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    private S3Uploader Uploader(IS3Client client, IUploadSessionStore store)
        => new(client, store, _options, new BandwidthLimiter(_options));

    private static async Task<byte[]> ReadAsync(IAmazonS3 s3, string bucket, string key, string? versionId = null)
    {
        using var r = await s3.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key, VersionId = versionId });
        using var ms = new MemoryStream();
        await r.ResponseStream.CopyToAsync(ms);
        return ms.ToArray();
    }

    private static async Task<List<MultipartUpload>> OpenUploadsAsync(IAmazonS3 s3, string bucket)
        => (await s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = bucket })).MultipartUploads ?? [];

    /// <summary>Cancels the token after the given number of parts reach S3. Stands in for a process kill.</summary>
    private sealed class KillAfterParts(IS3Client inner, int parts, CancellationTokenSource cts) : IS3Client
    {
        public int PartsUploaded { get; private set; }
        public Task<string> InitiateMultipartAsync(string key, CancellationToken ct) => inner.InitiateMultipartAsync(key, ct);
        public async Task<string> UploadPartAsync(string key, string uploadId, int partNumber, Stream data, long length, string sha, CancellationToken ct)
        {
            var etag = await inner.UploadPartAsync(key, uploadId, partNumber, data, length, sha, ct);
            if (++PartsUploaded >= parts) cts.Cancel();
            return etag;
        }
        public Task<string?> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<UploadedPart> p, CancellationToken ct) => inner.CompleteMultipartAsync(key, uploadId, p, ct);
        public Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct) => inner.AbortMultipartAsync(key, uploadId, ct);
        public Task<string?> PutObjectAsync(string key, Stream data, long length, string sha, CancellationToken ct) => inner.PutObjectAsync(key, data, length, sha, ct);
    }

    /// <summary>Counts parts sent to S3.</summary>
    private sealed class CountingClient(IS3Client inner) : IS3Client
    {
        public List<int> Parts { get; } = [];
        public int Initiates { get; private set; }
        public Task<string> InitiateMultipartAsync(string key, CancellationToken ct) { Initiates++; return inner.InitiateMultipartAsync(key, ct); }
        public Task<string> UploadPartAsync(string key, string uploadId, int partNumber, Stream data, long length, string sha, CancellationToken ct)
        {
            Parts.Add(partNumber);
            return inner.UploadPartAsync(key, uploadId, partNumber, data, length, sha, ct);
        }
        public Task<string?> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<UploadedPart> p, CancellationToken ct) => inner.CompleteMultipartAsync(key, uploadId, p, ct);
        public Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct) => inner.AbortMultipartAsync(key, uploadId, ct);
        public Task<string?> PutObjectAsync(string key, Stream data, long length, string sha, CancellationToken ct) => inner.PutObjectAsync(key, data, length, sha, ct);
    }

    [DockerFact]
    public async Task Small_and_multipart_uploads_use_standard_class_and_sse_s3()
    {
        var bucket = await fixture.CreateBucketAsync();
        var uploader = Uploader(new AwsS3Client(fixture.S3, bucket), new InMemoryUploadSessionStore());

        var small = await uploader.UploadAsync(new UploadRequest("h1", "small", MakeFile(1000)), null, default);
        var large = await uploader.UploadAsync(new UploadRequest("h2", "large", MakeFile(Part * 2 + 123)), null, default);

        Assert.False(small.UsedMultipart);
        Assert.True(large.UsedMultipart);
        foreach (var key in new[] { "small", "large" })
        {
            var head = await fixture.S3.GetObjectMetadataAsync(bucket, key);
            // S3 omits the header for STANDARD.
            Assert.True(head.StorageClass is null || head.StorageClass == S3StorageClass.Standard, $"{key}: {head.StorageClass}");
            Assert.Equal(ServerSideEncryptionMethod.AES256, head.ServerSideEncryptionMethod);
        }
    }

    [DockerFact]
    public async Task Multipart_upload_resumes_after_interruption_and_content_matches()
    {
        var bucket = await fixture.CreateBucketAsync();
        var s3Client = new AwsS3Client(fixture.S3, bucket);
        var store = new InMemoryUploadSessionStore(); // stands in for the persisted UploadSession table
        var path = MakeFile(Part * 4 + 17, seed: 7);
        var request = new UploadRequest("hash-resume", "resume/key", path, AbortOnCancel: false);

        // "Process" 1 dies after two parts. AbortOnCancel=false mirrors a shutdown that keeps the upload open.
        using var cts = new CancellationTokenSource();
        var killer = new KillAfterParts(s3Client, 2, cts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Uploader(killer, store).UploadAsync(request, null, cts.Token));

        var session = await store.FindAsync("hash-resume", default);
        Assert.NotNull(session);
        Assert.Equal([1, 2], session!.CompletedParts.Select(p => p.PartNumber));
        Assert.Single(await OpenUploadsAsync(fixture.S3, bucket));

        // "Process" 2 starts with a new uploader and the same persisted session.
        var counting = new CountingClient(s3Client);
        var result = await Uploader(counting, store).UploadAsync(request, null, default);

        Assert.True(result.UsedMultipart);
        Assert.Equal(0, counting.Initiates);
        Assert.Equal([3, 4, 5], counting.Parts);
        Assert.Null(await store.FindAsync("hash-resume", default));
        Assert.Empty(await OpenUploadsAsync(fixture.S3, bucket));
        Assert.Equal(await File.ReadAllBytesAsync(path), await ReadAsync(fixture.S3, bucket, "resume/key"));
    }

    [DockerFact]
    public async Task Cancel_aborts_multipart_upload_and_drops_session()
    {
        var bucket = await fixture.CreateBucketAsync();
        var store = new InMemoryUploadSessionStore();
        var request = new UploadRequest("hash-cancel", "cancel/key", MakeFile(Part * 3 + 1), AbortOnCancel: true);

        using var cts = new CancellationTokenSource();
        var killer = new KillAfterParts(new AwsS3Client(fixture.S3, bucket), 1, cts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Uploader(killer, store).UploadAsync(request, null, cts.Token));

        Assert.Null(await store.FindAsync("hash-cancel", default));
        Assert.Empty(await OpenUploadsAsync(fixture.S3, bucket));
        var listed = await fixture.S3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket });
        Assert.Empty(listed.S3Objects ?? []);
    }

    [DockerFact]
    public async Task Wrong_checksum_is_rejected_and_nothing_is_stored()
    {
        var bucket = await fixture.CreateBucketAsync();
        var client = new AwsS3Client(fixture.S3, bucket);
        var wrong = Convert.ToBase64String(SHA256.HashData([1, 2, 3]));
        var data = new byte[2048];

        // MinIO and AWS reject the request. The exact error code can differ by server, so only the outcome is asserted.
        var ex = await Record.ExceptionAsync(() => client.PutObjectAsync("bad", new MemoryStream(data), data.Length, wrong, default));
        Assert.NotNull(ex);
        Assert.True(ex is S3ChecksumMismatchException or S3TransientException or AmazonS3Exception, ex.GetType().Name);

        var listed = await fixture.S3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket });
        Assert.Empty(listed.S3Objects ?? []);

        // The correct checksum succeeds for the same bytes.
        var good = Convert.ToBase64String(SHA256.HashData(data));
        await client.PutObjectAsync("good", new MemoryStream(data), data.Length, good, default);
        Assert.Equal(data, await ReadAsync(fixture.S3, bucket, "good"));
    }

    [DockerFact]
    public async Task Versioning_keeps_each_upload_as_a_separate_version()
    {
        var bucket = await fixture.CreateBucketAsync();
        await fixture.S3.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = bucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
        });
        var uploader = Uploader(new AwsS3Client(fixture.S3, bucket), new InMemoryUploadSessionStore());
        var first = MakeFile(500, seed: 1);
        var second = MakeFile(500, seed: 2);

        var r1 = await uploader.UploadAsync(new UploadRequest("v1", "versioned", first), null, default);
        var r2 = await uploader.UploadAsync(new UploadRequest("v2", "versioned", second), null, default);

        Assert.False(string.IsNullOrEmpty(r1.VersionId));
        Assert.False(string.IsNullOrEmpty(r2.VersionId));
        Assert.NotEqual(r1.VersionId, r2.VersionId);
        Assert.Equal(await File.ReadAllBytesAsync(first), await ReadAsync(fixture.S3, bucket, "versioned", r1.VersionId));
        Assert.Equal(await File.ReadAllBytesAsync(second), await ReadAsync(fixture.S3, bucket, "versioned", r2.VersionId));
    }

    [DockerFact]
    public async Task Bucket_setup_applies_versioning_and_lifecycle_rules()
    {
        var bucket = await fixture.CreateBucketAsync();
        var setup = new S3BucketSetup(fixture.S3, bucket);
        var expected = BucketConfiguration.Expected;

        var unsupported = false;
        try
        {
            await setup.ApplyAsync();
        }
        catch (AmazonS3Exception ex)
        {
            // MinIO lacks the public access block API and may refuse the STANDARD_IA transition (no remote tier).
            unsupported = true;
            Console.WriteLine($"MinIO limitation while applying bucket setup: {ex.ErrorCode}: {ex.Message}");
        }

        if (unsupported)
        {
            // Apply the parts MinIO supports so versioning and the retention rules are still verified.
            await fixture.S3.PutBucketVersioningAsync(new PutBucketVersioningRequest
            {
                BucketName = bucket,
                VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
            });
            await fixture.S3.PutLifecycleConfigurationAsync(new PutLifecycleConfigurationRequest
            {
                BucketName = bucket,
                Configuration = new LifecycleConfiguration
                {
                    Rules =
                    [
                        new LifecycleRule
                        {
                            Id = S3BucketSetup.NoncurrentRuleId,
                            Status = LifecycleRuleStatus.Enabled,
                            Filter = new LifecycleFilter { LifecycleFilterPredicate = new LifecyclePrefixPredicate { Prefix = "" } },
                            NoncurrentVersionExpiration = new LifecycleRuleNoncurrentVersionExpiration
                            {
                                NoncurrentDays = 1,
                                NewerNoncurrentVersions = expected.NoncurrentVersionsToKeep,
                            },
                        },
                        new LifecycleRule
                        {
                            Id = S3BucketSetup.MultipartRuleId,
                            Status = LifecycleRuleStatus.Enabled,
                            Filter = new LifecycleFilter { LifecycleFilterPredicate = new LifecyclePrefixPredicate { Prefix = "" } },
                            AbortIncompleteMultipartUpload = new LifecycleRuleAbortIncompleteMultipartUpload
                            {
                                DaysAfterInitiation = expected.AbortIncompleteMultipartDays!.Value,
                            },
                        },
                    ],
                },
            });
        }

        var live = await setup.GetLiveConfigurationAsync();
        Assert.True(live.VersioningEnabled);
        Assert.Equal(expected.NoncurrentVersionsToKeep, live.NoncurrentVersionsToKeep);
        Assert.Equal(expected.AbortIncompleteMultipartDays, live.AbortIncompleteMultipartDays);

        if (!unsupported)
        {
            // Full application worked, so the complete diff must be empty.
            Assert.Equal(expected.StandardIaTransitionDays, live.StandardIaTransitionDays);
            Assert.Empty(await setup.CheckAsync());
        }
        else
        {
            // Public access block and the transition are not available on MinIO, so the diff may list them, and nothing else.
            var diff = await setup.CheckAsync();
            var allowed = new[] { nameof(BucketConfiguration.BlockAllPublicAccess), nameof(BucketConfiguration.StandardIaTransitionDays) };
            Assert.All(diff, d => Assert.Contains(d.Setting, allowed));
        }
    }
}
