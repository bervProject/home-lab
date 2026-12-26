using Microsoft.AspNetCore.DataProtection;

namespace BackupManager.Core.Settings;

/// <summary>
/// <see cref="ISettingsStore"/> that protects secret values with ASP.NET Core Data Protection
/// (Requirements 13.6, 8.6). Secrets are stored as <c>dp1:&lt;payload&gt;</c>; plain values must not use that prefix.
/// </summary>
public sealed class SettingsStore : ISettingsStore
{
    public const string SecretPrefix = "dp1:";
    public const string ProtectorPurpose = "BackupManager.Settings.Secrets.v1";

    private readonly ISettingRepository _repository;
    private readonly IDataProtector _protector;
    private readonly Logging.ISecretRegistry? _secrets;

    public SettingsStore(ISettingRepository repository, IDataProtectionProvider provider, Logging.ISecretRegistry? secrets = null)
    {
        _secrets = secrets;
        _repository = repository;
        _protector = provider.CreateProtector(ProtectorPurpose);
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        var value = await _repository.GetAsync(Validate(key), ct);
        if (value is not null && value.StartsWith(SecretPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"Setting '{key}' is a secret. Use GetSecretAsync.");
        return value;
    }

    public Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.StartsWith(SecretPrefix, StringComparison.Ordinal))
            throw new ArgumentException($"Plain values must not start with '{SecretPrefix}'.", nameof(value));
        return _repository.SetAsync(Validate(key), value, ct);
    }

    public async Task<string?> GetSecretAsync(string key, CancellationToken ct = default)
    {
        var stored = await _repository.GetAsync(Validate(key), ct);
        if (stored is null) return null;
        if (!stored.StartsWith(SecretPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"Setting '{key}' is not stored as a secret.");
        var secret = _protector.Unprotect(stored[SecretPrefix.Length..]);
        _secrets?.Register(secret);
        return secret;
    }

    public Task SetSecretAsync(string key, string value, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        // Register before persisting so the value is masked from the first log line that could contain it.
        _secrets?.Register(value);
        return _repository.SetAsync(Validate(key), SecretPrefix + _protector.Protect(value), ct);
    }

    public Task<bool> RemoveAsync(string key, CancellationToken ct = default) =>
        _repository.RemoveAsync(Validate(key), ct);

    private static string Validate(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return key;
    }
}
