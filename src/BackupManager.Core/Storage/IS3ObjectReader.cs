namespace BackupManager.Core.Storage;

/// <summary>The requested S3 object does not exist.</summary>
public sealed class S3ObjectNotFoundException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Read side of S3 used by restore. Kept separate from <see cref="IS3Client"/> so upload fakes are unaffected.</summary>
public interface IS3ObjectReader
{
    /// <summary>Opens the object for streaming. The caller disposes the stream. Throws <see cref="S3ObjectNotFoundException"/> when missing.</summary>
    Task<Stream> GetObjectAsync(string key, CancellationToken ct);
}
