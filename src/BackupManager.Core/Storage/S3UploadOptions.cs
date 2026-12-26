namespace BackupManager.Core.Storage;

/// <summary>Uploader settings. Values are read at use time, so changing the bandwidth limit takes effect on the next chunk.</summary>
public sealed class S3UploadOptions
{
    public const long MinPartSize = 5L * 1024 * 1024;
    public const int MaxParts = 10_000;

    /// <summary>Files larger than this use multipart upload (Requirement 6.2).</summary>
    public long MultipartThresholdBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>Preferred part size. Raised automatically when the file would need more than 10,000 parts.</summary>
    public long PartSizeBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>Maximum retries after the first attempt, per part (Requirement 6.5).</summary>
    public int RetryLimit { get; set; } = 5;

    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Upload rate cap in bytes per second. Zero or less means unlimited (Requirement 6.8).</summary>
    public long BandwidthLimitBytesPerSecond { get; set; }
}
