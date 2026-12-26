using BackupManager.Core.Storage;

namespace BackupManager.Tests;

public class S3UploaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly S3UploadOptions _options = new()
    {
        MultipartThresholdBytes = 10, PartSizeBytes = S3UploadOptions.MinPartSize,
        RetryLimit = 2, BaseDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero,
    };

    public void Dispose() => Directory.Delete(_dir, true);

    private string MakeFile(long size)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    private S3Uploader Create(FakeS3 s3, IUploadSessionStore store)
        => new(s3, store, _options, new BandwidthLimiter(_options));

    [Fact]
    public async Task Small_file_uses_single_put()
    {
        _options.MultipartThresholdBytes = 100;
        var s3 = new FakeS3();
        var result = await Create(s3, new InMemoryUploadSessionStore())
            .UploadAsync(new UploadRequest("h", "k", MakeFile(50)), null, default);
        Assert.False(result.UsedMultipart);
        Assert.Equal(1, s3.Puts);
    }

    [Fact]
    public async Task Large_file_uploads_all_parts_and_clears_session()
    {
        var s3 = new FakeS3();
        var store = new InMemoryUploadSessionStore();
        var result = await Create(s3, store).UploadAsync(new UploadRequest("h", "k", MakeFile(S3UploadOptions.MinPartSize * 2 + 1)), null, default);
        Assert.True(result.UsedMultipart);
        Assert.Equal([1, 2, 3], s3.CompletedWith!.Select(p => p.PartNumber));
        Assert.Null(await store.FindAsync("h", default));
    }

    [Fact]
    public async Task Resume_skips_persisted_parts()
    {
        var s3 = new FakeS3();
        var store = new InMemoryUploadSessionStore();
        var session = await store.CreateAsync("h", "existing", S3UploadOptions.MinPartSize, default);
        await store.SaveProgressAsync(session.Id, [new UploadedPart(1, "e1")], default);

        await Create(s3, store).UploadAsync(new UploadRequest("h", "k", MakeFile(S3UploadOptions.MinPartSize * 2)), null, default);

        Assert.Equal(0, s3.Initiates);
        Assert.Equal([2], s3.UploadedParts);
        Assert.Equal("e1", s3.CompletedWith![0].ETag);
    }

    [Fact]
    public async Task Transient_failures_are_retried_then_surface_after_limit()
    {
        var s3 = new FakeS3 { PartFailures = 2 };
        await Create(s3, new InMemoryUploadSessionStore())
            .UploadAsync(new UploadRequest("h", "k", MakeFile(S3UploadOptions.MinPartSize + 1)), null, default);

        var failing = new FakeS3 { PartFailures = 99 };
        await Assert.ThrowsAsync<S3TransientException>(() => Create(failing, new InMemoryUploadSessionStore())
            .UploadAsync(new UploadRequest("h2", "k", MakeFile(S3UploadOptions.MinPartSize + 1)), null, default));
        Assert.Equal(_options.RetryLimit + 1, failing.PartAttempts);
    }

    [Fact]
    public async Task Credential_error_is_not_retried()
    {
        var s3 = new FakeS3 { CredentialFailure = true };
        await Assert.ThrowsAsync<S3CredentialException>(() => Create(s3, new InMemoryUploadSessionStore())
            .UploadAsync(new UploadRequest("h", "k", MakeFile(S3UploadOptions.MinPartSize + 1)), null, default));
        Assert.Equal(1, s3.PartAttempts);
    }

    [Fact]
    public async Task Cancel_aborts_multipart_and_removes_session()
    {
        using var cts = new CancellationTokenSource();
        var s3 = new FakeS3 { OnPart = cts.Cancel };
        var store = new InMemoryUploadSessionStore();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(s3, store)
            .UploadAsync(new UploadRequest("h", "k", MakeFile(S3UploadOptions.MinPartSize * 2)), null, cts.Token));
        Assert.Equal(1, s3.Aborts);
        Assert.Null(await store.FindAsync("h", default));
    }

    [Fact]
    public async Task Cancel_without_abort_keeps_session_for_resume()
    {
        using var cts = new CancellationTokenSource();
        var s3 = new FakeS3 { OnPart = cts.Cancel };
        var store = new InMemoryUploadSessionStore();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(s3, store)
            .UploadAsync(new UploadRequest("h", "k", MakeFile(S3UploadOptions.MinPartSize * 2), AbortOnCancel: false), null, cts.Token));
        Assert.Equal(0, s3.Aborts);
        Assert.NotNull(await store.FindAsync("h", default));
    }

    [Fact]
    public async Task Bandwidth_limiter_paces_requests()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        _options.BandwidthLimitBytesPerSecond = 100;
        var limiter = new BandwidthLimiter(_options, time);
        await limiter.AcquireAsync(100, default); // free: starts immediately
        var second = limiter.AcquireAsync(100, default);
        Assert.False(second.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        await second;
    }

    [Fact]
    public void Backoff_is_bounded()
    {
        var max = TimeSpan.FromSeconds(30);
        foreach (var attempt in new[] { -1, 0, 1, 5, 50, int.MaxValue })
        foreach (var jitter in new[] { -1.0, 0, 0.5, 1, 7, double.NaN })
        {
            var d = RetryPolicy.ComputeDelay(attempt, TimeSpan.FromSeconds(1), max, jitter);
            Assert.InRange(d, TimeSpan.Zero, max);
        }
    }

    private sealed class FakeS3 : IS3Client
    {
        public int Puts, Initiates, Aborts, PartAttempts, PartFailures;
        public bool CredentialFailure;
        public Action? OnPart;
        public List<int> UploadedParts = [];
        public IReadOnlyList<UploadedPart>? CompletedWith;

        public Task<string> InitiateMultipartAsync(string key, CancellationToken ct) { Initiates++; return Task.FromResult("uid"); }

        public Task<string> UploadPartAsync(string key, string uploadId, int partNumber, Stream data, long length, string sha256Base64, CancellationToken ct)
        {
            PartAttempts++;
            if (CredentialFailure) throw new S3CredentialException("bad");
            if (PartFailures > 0) { PartFailures--; throw new S3TransientException("503"); }
            UploadedParts.Add(partNumber);
            OnPart?.Invoke();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult($"etag{partNumber}");
        }

        public Task<string?> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<UploadedPart> parts, CancellationToken ct)
        { CompletedWith = parts; return Task.FromResult<string?>("v1"); }

        public Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct) { Aborts++; return Task.CompletedTask; }

        public Task<string?> PutObjectAsync(string key, Stream data, long length, string sha256Base64, CancellationToken ct)
        { Puts++; return Task.FromResult<string?>("v1"); }
    }
}
