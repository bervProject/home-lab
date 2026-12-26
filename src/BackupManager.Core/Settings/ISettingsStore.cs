namespace BackupManager.Core.Settings;

/// <summary>Typed access to settings. Secret values are encrypted before they reach persistence.</summary>
public interface ISettingsStore
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string value, CancellationToken ct = default);

    /// <summary>Returns the decrypted secret, or null if the key is not set.</summary>
    Task<string?> GetSecretAsync(string key, CancellationToken ct = default);

    /// <summary>Encrypts the value with Data Protection and stores it.</summary>
    Task SetSecretAsync(string key, string value, CancellationToken ct = default);

    Task<bool> RemoveAsync(string key, CancellationToken ct = default);
}
