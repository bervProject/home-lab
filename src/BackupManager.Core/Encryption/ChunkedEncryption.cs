using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BackupManager.Core.Encryption;

/// <summary>
/// Chunked AES-256-GCM file encryption (Requirements 8.2, 8.3).
/// <para>
/// Object layout (all integers big-endian):
/// <code>
/// magic "BME1"(4) | version(1) | chunkSize(4) | nonceSalt(8) | wrapNonce(12) | wrappedKey(32) | wrapTag(16)   = 77-byte header
/// then per chunk: ciphertext(len) | tag(16)
/// </code>
/// The per-file key is random and wrapped with AES-256-GCM under the Master_Key; the wrap AAD is the first 17 header bytes.
/// Chunk nonce = nonceSalt(8) | chunkIndex(4). Chunk AAD = full header | finalFlag(1), so reordering, dropping, or
/// truncating chunks fails authentication. Every chunk holds <c>chunkSize</c> plaintext bytes except the final one,
/// which holds 0..chunkSize bytes (an empty file is one empty final chunk).
/// </para>
/// </summary>
public static class ChunkedEncryption
{
    public const int KeySize = 32;
    public const int DefaultChunkSize = 1024 * 1024;
    public const int MaxChunkSize = 64 * 1024 * 1024;
    public const int HeaderSize = 77;

    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int SaltSize = 8;
    private const int WrapAadSize = 4 + 1 + 4 + SaltSize;
    private const byte Version = 1;
    private static readonly byte[] Magic = "BME1"u8.ToArray();

    public static async Task EncryptAsync(Stream input, Stream output, byte[] masterKey, int chunkSize = DefaultChunkSize, CancellationToken ct = default)
    {
        RequireKey(masterKey);
        if (chunkSize < 1 || chunkSize > MaxChunkSize) throw new ArgumentOutOfRangeException(nameof(chunkSize));

        var fileKey = RandomNumberGenerator.GetBytes(KeySize);
        try
        {
            var header = new byte[HeaderSize];
            Magic.CopyTo(header, 0);
            header[4] = Version;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(5), (uint)chunkSize);
            RandomNumberGenerator.Fill(header.AsSpan(9, SaltSize));
            RandomNumberGenerator.Fill(header.AsSpan(WrapAadSize, NonceSize));
            using (var wrap = new AesGcm(masterKey, TagSize))
            {
                wrap.Encrypt(header.AsSpan(WrapAadSize, NonceSize), fileKey,
                    header.AsSpan(WrapAadSize + NonceSize, KeySize),
                    header.AsSpan(WrapAadSize + NonceSize + KeySize, TagSize),
                    header.AsSpan(0, WrapAadSize));
            }
            await output.WriteAsync(header, ct);

            using var aes = new AesGcm(fileKey, TagSize);
            var current = new byte[chunkSize];
            var next = new byte[chunkSize];
            var cipher = new byte[chunkSize];
            var tag = new byte[TagSize];
            var nonce = new byte[NonceSize];
            header.AsSpan(9, SaltSize).CopyTo(nonce);

            var curLen = await input.ReadAtLeastAsync(current, chunkSize, throwOnEndOfStream: false, ct);
            uint index = 0;
            while (true)
            {
                var nextLen = curLen == chunkSize ? await input.ReadAtLeastAsync(next, chunkSize, throwOnEndOfStream: false, ct) : 0;
                var isFinal = nextLen == 0;

                BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(SaltSize), index);
                aes.Encrypt(nonce, current.AsSpan(0, curLen), cipher.AsSpan(0, curLen), tag, ChunkAad(header, isFinal));
                await output.WriteAsync(cipher.AsMemory(0, curLen), ct);
                await output.WriteAsync(tag, ct);

                if (isFinal) break;
                if (index == uint.MaxValue) throw new InvalidOperationException("Input is too large.");
                index++;
                (current, next) = (next, current);
                curLen = nextLen;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    /// <summary>Decrypts to <paramref name="output"/>. Throws <see cref="KeyException"/> before writing anything when the key is wrong.</summary>
    public static async Task DecryptAsync(Stream input, Stream output, byte[] masterKey, CancellationToken ct = default)
    {
        RequireKey(masterKey);
        var (header, fileKey, chunkSize) = await ReadHeaderAsync(input, masterKey, ct);
        try { await DecryptBodyAsync(input, output, header, fileKey, chunkSize, ct); }
        finally { CryptographicOperations.ZeroMemory(fileKey); }
    }

    /// <summary>
    /// Decrypts to <paramref name="outputPath"/> atomically. On a key error or any other failure no file is left
    /// at the destination and no temporary file remains (Requirement 8.8).
    /// </summary>
    public static async Task DecryptToFileAsync(Stream input, string outputPath, byte[] masterKey, CancellationToken ct = default)
    {
        RequireKey(masterKey);
        var (header, fileKey, chunkSize) = await ReadHeaderAsync(input, masterKey, ct); // key error surfaces before any file exists
        var full = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, "." + Path.GetFileName(full) + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await DecryptBodyAsync(input, fs, header, fileKey, chunkSize, ct);
                await fs.FlushAsync(ct);
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, full, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    private static async Task<(byte[] Header, byte[] FileKey, int ChunkSize)> ReadHeaderAsync(Stream input, byte[] masterKey, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        var read = await input.ReadAtLeastAsync(header, HeaderSize, throwOnEndOfStream: false, ct);
        if (read < HeaderSize || !header.AsSpan(0, 4).SequenceEqual(Magic))
            throw new EncryptedDataException("Not a Backup Manager encrypted object.");
        if (header[4] != Version)
            throw new EncryptedDataException($"Unsupported encryption format version {header[4]}.");
        var chunkSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5));
        if (chunkSize < 1 || chunkSize > MaxChunkSize)
            throw new EncryptedDataException("Invalid chunk size in header.");

        var fileKey = new byte[KeySize];
        try
        {
            using var wrap = new AesGcm(masterKey, TagSize);
            wrap.Decrypt(header.AsSpan(WrapAadSize, NonceSize),
                header.AsSpan(WrapAadSize + NonceSize, KeySize),
                header.AsSpan(WrapAadSize + NonceSize + KeySize, TagSize),
                fileKey, header.AsSpan(0, WrapAadSize));
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(fileKey);
            throw new KeyException("The supplied Master_Key does not unwrap the file key.");
        }
        return (header, fileKey, (int)chunkSize);
    }

    private static async Task DecryptBodyAsync(Stream input, Stream output, byte[] header, byte[] fileKey, int chunkSize, CancellationToken ct)
    {
        using var aes = new AesGcm(fileKey, TagSize);
        var frame = chunkSize + TagSize;
        var current = new byte[frame];
        var next = new byte[frame];
        var plain = new byte[chunkSize];
        var nonce = new byte[NonceSize];
        header.AsSpan(9, SaltSize).CopyTo(nonce);

        var curLen = await input.ReadAtLeastAsync(current, frame, throwOnEndOfStream: false, ct);
        uint index = 0;
        while (true)
        {
            if (curLen < TagSize) throw new EncryptedDataException("Encrypted object is truncated.");
            var nextLen = curLen == frame ? await input.ReadAtLeastAsync(next, frame, throwOnEndOfStream: false, ct) : 0;
            var isFinal = nextLen == 0;

            var dataLen = curLen - TagSize;
            BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(SaltSize), index);
            try
            {
                aes.Decrypt(nonce, current.AsSpan(0, dataLen), current.AsSpan(dataLen, TagSize), plain.AsSpan(0, dataLen), ChunkAad(header, isFinal));
            }
            catch (CryptographicException ex)
            {
                throw new EncryptedDataException("Encrypted object is corrupt, truncated, or modified.", ex);
            }
            await output.WriteAsync(plain.AsMemory(0, dataLen), ct);

            if (isFinal) break;
            index++;
            (current, next) = (next, current);
            curLen = nextLen;
        }
    }

    private static byte[] ChunkAad(byte[] header, bool isFinal)
    {
        var aad = new byte[HeaderSize + 1];
        header.CopyTo(aad, 0);
        aad[HeaderSize] = isFinal ? (byte)1 : (byte)0;
        return aad;
    }

    private static void RequireKey(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != KeySize) throw new ArgumentException($"Master_Key must be {KeySize} bytes.", nameof(key));
    }
}
