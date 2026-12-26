namespace BackupManager.Core.Storage;

/// <summary>A completed multipart part.</summary>
public sealed record UploadedPart(int PartNumber, string ETag, string? ChecksumSha256 = null);

/// <summary>Network error, throttling, or 5xx. Retried with backoff.</summary>
public class S3TransientException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The checksum S3 computed differs from the one sent. The part is uploaded again.</summary>
public sealed class S3ChecksumMismatchException(string message, Exception? inner = null) : S3TransientException(message, inner);

/// <summary>Invalid or expired credentials. Never retried (Requirement 6.9).</summary>
public sealed class S3CredentialException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The multipart upload ID no longer exists on S3 (aborted, or removed by the lifecycle rule).</summary>
public sealed class S3UploadNotFoundException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Minimal S3 surface used by the uploader. Implemented over the AWS SDK and replaceable in tests.</summary>
public interface IS3Client
{
    /// <summary>Starts a multipart upload with storage class STANDARD and SSE-S3.</summary>
    Task<string> InitiateMultipartAsync(string key, CancellationToken ct);

    /// <summary>Uploads one part. <paramref name="sha256Base64"/> is sent as the part checksum.</summary>
    Task<string> UploadPartAsync(string key, string uploadId, int partNumber, Stream data, long length, string sha256Base64, CancellationToken ct);

    /// <summary>Completes the upload and returns the object VersionId, or null if the bucket is unversioned.</summary>
    Task<string?> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<UploadedPart> parts, CancellationToken ct);

    Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct);

    /// <summary>Single request upload with storage class STANDARD and SSE-S3. Returns the VersionId, or null.</summary>
    Task<string?> PutObjectAsync(string key, Stream data, long length, string sha256Base64, CancellationToken ct);
}
