using System.Security.Cryptography;
using System.Text;

namespace BackupManager.Core.Encryption;

/// <summary>Names client-side encrypted Content_Objects with HMAC-SHA-256 of the content (Requirement 8.4).</summary>
public static class ObjectNamer
{
    private static readonly byte[] Info = "backup-manager object-name v1"u8.ToArray();

    /// <summary>Hex HMAC-SHA-256 of the content, keyed by a subkey derived from the Master_Key.</summary>
    public static async Task<string> ComputeHashAsync(Stream content, byte[] masterKey, CancellationToken ct = default)
    {
        var key = DeriveNamingKey(masterKey);
        try
        {
            using var hmac = new HMACSHA256(key);
            return Convert.ToHexStringLower(await hmac.ComputeHashAsync(content, ct));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static string ComputeHash(ReadOnlySpan<byte> content, byte[] masterKey)
    {
        var key = DeriveNamingKey(masterKey);
        try { return Convert.ToHexStringLower(HMACSHA256.HashData(key, content)); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>S3 key in the content-addressed layout: <c>data/&lt;prefix&gt;/&lt;hash&gt;</c>.</summary>
    public static string ToS3Key(string hash) => $"data/{hash[..2]}/{hash}";

    private static byte[] DeriveNamingKey(byte[] masterKey)
    {
        ArgumentNullException.ThrowIfNull(masterKey);
        if (masterKey.Length != ChunkedEncryption.KeySize)
            throw new ArgumentException($"Master_Key must be {ChunkedEncryption.KeySize} bytes.", nameof(masterKey));
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, salt: null, info: Info);
    }
}
