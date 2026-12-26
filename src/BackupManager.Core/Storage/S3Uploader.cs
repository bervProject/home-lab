using System.Security.Cryptography;

namespace BackupManager.Core.Storage;

/// <summary>One file to upload.</summary>
/// <param name="ContentSha256">Content object identity. Keys the persisted upload session.</param>
/// <param name="AbortOnCancel">When true, cancellation aborts the open multipart upload and drops the session (Requirement 6.7).
/// Pass false for a service shutdown so the next start resumes (Requirement 6.4).</param>
public sealed record UploadRequest(string ContentSha256, string Key, string FilePath, bool AbortOnCancel = true);

public sealed record UploadResult(string Key, string? VersionId, long Size, bool UsedMultipart);

public interface IS3Uploader
{
    Task<UploadResult> UploadAsync(UploadRequest request, IProgress<long>? progress, CancellationToken ct);
}

/// <summary>Resumable S3 uploader (Requirements 6.1 to 6.9, 8.1).</summary>
public sealed class S3Uploader(
    IS3Client client,
    IUploadSessionStore sessions,
    S3UploadOptions options,
    BandwidthLimiter limiter,
    TimeProvider? timeProvider = null,
    Func<double>? jitterSource = null) : IS3Uploader
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Func<double> _jitter = jitterSource ?? Random.Shared.NextDouble;

    public async Task<UploadResult> UploadAsync(UploadRequest request, IProgress<long>? progress, CancellationToken ct)
    {
        var size = new FileInfo(request.FilePath).Length;
        if (size <= options.MultipartThresholdBytes)
        {
            var version = await WithRetryAsync(() => PutSingleAsync(request, size, ct), ct);
            progress?.Report(size);
            return new UploadResult(request.Key, version, size, false);
        }

        try
        {
            var version = await UploadMultipartAsync(request, size, progress, ct);
            return new UploadResult(request.Key, version, size, true);
        }
        catch (OperationCanceledException) when (request.AbortOnCancel)
        {
            await AbortAsync(request, CancellationToken.None);
            throw;
        }
    }

    private async Task<string?> PutSingleAsync(UploadRequest request, long size, CancellationToken ct)
    {
        string checksum;
        await using (var hashStream = OpenRead(request.FilePath))
            checksum = Convert.ToBase64String(await SHA256.HashDataAsync(hashStream, ct));

        await using var file = OpenRead(request.FilePath);
        await using var throttled = new ThrottledStream(file, limiter, ct);
        return await client.PutObjectAsync(request.Key, throttled, size, checksum, ct);
    }

    private async Task<string?> UploadMultipartAsync(UploadRequest request, long size, IProgress<long>? progress, CancellationToken ct)
    {
        var restarted = false;
        while (true)
        {
            var session = await sessions.FindAsync(request.ContentSha256, ct);
            if (session is null)
            {
                var uploadId = await WithRetryAsync(() => client.InitiateMultipartAsync(request.Key, ct), ct);
                session = await sessions.CreateAsync(request.ContentSha256, uploadId, ChoosePartSize(size), ct);
            }

            try
            {
                return await RunSessionAsync(request, size, session, progress, ct);
            }
            catch (S3UploadNotFoundException) when (!restarted)
            {
                // The upload ID is gone on S3. Start over once with a fresh upload.
                restarted = true;
                await sessions.DeleteAsync(session.Id, ct);
            }
        }
    }

    private async Task<string?> RunSessionAsync(UploadRequest request, long size, UploadSessionState session, IProgress<long>? progress, CancellationToken ct)
    {
        var partSize = session.PartSize;
        var totalParts = (int)((size + partSize - 1) / partSize);
        var done = session.CompletedParts.ToDictionary(p => p.PartNumber);
        var transferred = done.Keys.Sum(n => PartLength(n, partSize, size));
        if (transferred > 0) progress?.Report(transferred);

        var buffer = new byte[partSize];
        await using var file = OpenRead(request.FilePath);

        for (var number = 1; number <= totalParts; number++)
        {
            if (done.ContainsKey(number)) continue;

            var length = (int)PartLength(number, partSize, size);
            file.Seek((number - 1L) * partSize, SeekOrigin.Begin);
            await file.ReadExactlyAsync(buffer.AsMemory(0, length), ct);
            var checksum = Convert.ToBase64String(SHA256.HashData(buffer.AsSpan(0, length)));

            var etag = await WithRetryAsync(async () =>
            {
                await using var part = new ThrottledStream(new MemoryStream(buffer, 0, length, writable: false), limiter, ct);
                return await client.UploadPartAsync(request.Key, session.UploadId, number, part, length, checksum, ct);
            }, ct);

            done[number] = new UploadedPart(number, etag, checksum);
            await sessions.SaveProgressAsync(session.Id, done.Values.OrderBy(p => p.PartNumber).ToList(), ct);
            transferred += length;
            progress?.Report(transferred);
        }

        // Parts saved by an older session carry no checksum. S3 requires one per part when the upload used SHA-256.
        foreach (var number in done.Keys.Where(n => done[n].ChecksumSha256 is null).ToList())
        {
            var length = (int)PartLength(number, partSize, size);
            file.Seek((number - 1L) * partSize, SeekOrigin.Begin);
            await file.ReadExactlyAsync(buffer.AsMemory(0, length), ct);
            done[number] = done[number] with { ChecksumSha256 = Convert.ToBase64String(SHA256.HashData(buffer.AsSpan(0, length))) };
        }

        var parts = done.Values.OrderBy(p => p.PartNumber).ToList();
        var version = await WithRetryAsync(() => client.CompleteMultipartAsync(request.Key, session.UploadId, parts, ct), ct);
        await sessions.DeleteAsync(session.Id, ct);
        return version;
    }

    /// <summary>Aborts the open multipart upload for the request and removes its session. Safe to call when none exists.</summary>
    public async Task AbortAsync(UploadRequest request, CancellationToken ct)
    {
        var session = await sessions.FindAsync(request.ContentSha256, ct);
        if (session is null) return;
        try
        {
            await client.AbortMultipartAsync(request.Key, session.UploadId, ct);
        }
        finally
        {
            await sessions.DeleteAsync(session.Id, ct);
        }
    }

    /// <summary>Retries transient failures with backoff. Credential and other errors propagate immediately (Requirement 6.9).</summary>
    private async Task<T> WithRetryAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch (S3TransientException) when (attempt < options.RetryLimit)
            {
                var delay = RetryPolicy.ComputeDelay(attempt + 1, options.BaseDelay, options.MaxDelay, _jitter());
                await Task.Delay(delay, _time, ct);
            }
        }
    }

    private long ChoosePartSize(long size)
    {
        var minForCount = (size + S3UploadOptions.MaxParts - 1) / S3UploadOptions.MaxParts;
        return Math.Max(Math.Max(options.PartSizeBytes, S3UploadOptions.MinPartSize), minForCount);
    }

    private static long PartLength(int number, long partSize, long size)
        => Math.Min(partSize, size - (number - 1L) * partSize);

    private static FileStream OpenRead(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
}
