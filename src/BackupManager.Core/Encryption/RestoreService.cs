using BackupManager.Core.Storage;

namespace BackupManager.Core.Encryption;

/// <summary>
/// Restores one client-side encrypted object: downloads it, unwraps the per-file key with the Master_Key,
/// decrypts, and writes the output atomically. A wrong key or corrupt object leaves no file at the destination
/// (Requirements 8.7, 8.8, 8.9). The CLI and the API both call this class so decryption is shared.
/// </summary>
public sealed class RestoreService(IS3ObjectReader reader)
{
    /// <summary>
    /// Restores <paramref name="objectKey"/> to <paramref name="outputPath"/>.
    /// Throws <see cref="KeyException"/>, <see cref="EncryptedDataException"/>, or <see cref="S3ObjectNotFoundException"/>.
    /// </summary>
    public async Task RestoreAsync(string objectKey, string outputPath, byte[] masterKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        await using var stream = await reader.GetObjectAsync(objectKey, ct);
        await ChunkedEncryption.DecryptToFileAsync(stream, outputPath, masterKey, ct);
    }
}
