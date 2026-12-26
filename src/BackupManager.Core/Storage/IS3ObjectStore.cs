namespace BackupManager.Core.Storage;

/// <summary>An object listed from the bucket.</summary>
public sealed record S3ObjectInfo(string Key, long Size, DateTime LastModifiedUtc);

/// <summary>
/// List and delete side of S3, used by the backup Job for Manifests and staged deletes. Kept apart from
/// <see cref="IS3Client"/> (uploads) and <see cref="IS3ObjectReader"/> (reads) so each fake stays small.
/// </summary>
public interface IS3ObjectStore
{
    /// <summary>Lists every object whose key starts with <paramref name="prefix"/> (all pages).</summary>
    Task<IReadOnlyList<S3ObjectInfo>> ListObjectsAsync(string prefix, CancellationToken ct);

    /// <summary>Deletes the object. Succeeds when the object is already gone. On a versioned bucket this adds a delete marker.</summary>
    Task DeleteObjectAsync(string key, CancellationToken ct);
}
