using System.Security.Cryptography;
using BackupManager.Core.Logging;
using BackupManager.Core.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Core.Encryption;

/// <summary>Result of <see cref="MasterKeyService.GetOrCreateAsync"/>.</summary>
/// <param name="Key">Raw 32-byte key.</param>
/// <param name="DisplayKey">Text form to show the user once for offline storage; null when the key already existed.</param>
public sealed record MasterKeyResult(byte[] Key, string? DisplayKey)
{
    public bool IsNew => DisplayKey is not null;
}

/// <summary>
/// Generates, stores, and loads the Master_Key. Storage uses <see cref="ISettingsStore"/> secrets, which are
/// protected by Data Protection (DPAPI on Windows, a 0600 key file on Linux) (Requirements 8.5, 8.6).
/// </summary>
public sealed class MasterKeyService
{
    public const string SettingKey = "encryption.masterKey";

    private readonly ISettingsStore _settings;
    private readonly ISecretRegistry? _secrets;

    public MasterKeyService(ISettingsStore settings, ISecretRegistry? secrets = null)
    {
        _settings = settings;
        _secrets = secrets;
    }

    /// <summary>
    /// Returns the stored key. On first use generates a random key, stores it, and returns its display text
    /// so the caller can show it for offline storage.
    /// </summary>
    public async Task<MasterKeyResult> GetOrCreateAsync(CancellationToken ct = default)
    {
        var existing = await GetAsync(ct);
        if (existing is not null) return new MasterKeyResult(existing, null);

        var key = RandomNumberGenerator.GetBytes(ChunkedEncryption.KeySize);
        var text = Format(key);
        await _settings.SetSecretAsync(SettingKey, text, ct);
        _secrets?.Register(text);
        return new MasterKeyResult(key, text);
    }

    /// <summary>Returns the stored key, or null when none has been generated.</summary>
    public async Task<byte[]?> GetAsync(CancellationToken ct = default)
    {
        var text = await _settings.GetSecretAsync(SettingKey, ct);
        if (text is null) return null;
        _secrets?.Register(text);
        return Parse(text);
    }

    /// <summary>Text form shown to the user: Base64 of the 32 key bytes.</summary>
    public static string Format(byte[] key) => Convert.ToBase64String(key);

    /// <summary>Parses user-supplied key text. Whitespace is ignored. Throws <see cref="FormatException"/> when invalid.</summary>
    public static byte[] Parse(string text)
    {
        var cleaned = new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
        byte[] key;
        try { key = Convert.FromBase64String(cleaned); }
        catch (FormatException) { throw new FormatException("The Master_Key is not valid Base64."); }
        if (key.Length != ChunkedEncryption.KeySize)
            throw new FormatException($"The Master_Key must decode to {ChunkedEncryption.KeySize} bytes.");
        return key;
    }
}

public static class EncryptionServiceCollectionExtensions
{
    public static IServiceCollection AddBackupManagerEncryption(this IServiceCollection services)
    {
        services.AddSingleton<MasterKeyService>(sp =>
            new MasterKeyService(sp.GetRequiredService<ISettingsStore>(), sp.GetService<ISecretRegistry>()));
        return services;
    }
}
