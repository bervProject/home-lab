using BackupManager.Core.Storage;
using FsCheck;
using FsCheck.Xunit;

namespace BackupManager.Tests;

public class RetryBackoffPropertyTests
{
    /// <summary>
    /// Feature: local-disk-backup-manager, Property 15: Retry backoff is bounded (delay part).
    /// **Validates: Requirements 6.5**
    /// </summary>
    [Property(MaxTest = 200)]
    public bool Delay_Is_NonNegative_And_Not_Above_MaxDelay(int attempt, int baseMs, int maxMs, double jitter)
    {
        // Include non-positive and extreme inputs on purpose: the bound must hold for any config.
        var baseDelay = TimeSpan.FromMilliseconds(baseMs);
        var maxDelay = TimeSpan.FromMilliseconds(maxMs);

        var delay = RetryPolicy.ComputeDelay(attempt, baseDelay, maxDelay, jitter);

        return delay >= TimeSpan.Zero && delay <= (maxDelay > TimeSpan.Zero ? maxDelay : TimeSpan.Zero);
    }

    /// <summary>
    /// Feature: local-disk-backup-manager, Property 15: Retry backoff is bounded (attempt limit part).
    /// **Validates: Requirements 6.5**
    /// </summary>
    [Property(MaxTest = 100)]
    public bool Attempts_Do_Not_Exceed_Retry_Limit(byte limit)
    {
        var retryLimit = limit % 8;
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(dir, "f");
            File.WriteAllBytes(path, new byte[10]);
            var options = new S3UploadOptions
            {
                MultipartThresholdBytes = 100, RetryLimit = retryLimit,
                BaseDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero,
            };
            var client = new AlwaysTransientClient();
            var uploader = new S3Uploader(client, new InMemoryUploadSessionStore(), options, new BandwidthLimiter(options));

            var threw = false;
            try
            {
                uploader.UploadAsync(new UploadRequest("h", "k", path), null, default).GetAwaiter().GetResult();
            }
            catch (S3TransientException)
            {
                threw = true;
            }

            // One initial attempt plus at most RetryLimit retries.
            return threw && client.Calls == retryLimit + 1;
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class AlwaysTransientClient : IS3Client
    {
        public int Calls;

        public Task<string?> PutObjectAsync(string key, Stream data, long length, string sha256Base64, CancellationToken ct)
        {
            Calls++;
            throw new S3TransientException("transient");
        }

        public Task<string> InitiateMultipartAsync(string key, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> UploadPartAsync(string key, string uploadId, int partNumber, Stream data, long length, string sha256Base64, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<UploadedPart> parts, CancellationToken ct) => throw new NotSupportedException();
        public Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct) => throw new NotSupportedException();
    }
}
