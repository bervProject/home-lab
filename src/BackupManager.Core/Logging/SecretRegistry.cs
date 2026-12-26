namespace BackupManager.Core.Logging;

/// <summary>Holds secret values that must never appear in log output (Requirement 13.7).</summary>
public interface ISecretRegistry
{
    /// <summary>Registers a secret value. Null, empty, and whitespace-only values are ignored.</summary>
    void Register(string? secret);

    /// <summary>Returns <paramref name="text"/> with every registered secret replaced by <see cref="SecretRegistry.Mask"/>.</summary>
    string Redact(string text);

    /// <summary>True when <paramref name="text"/> contains a registered secret.</summary>
    bool ContainsSecret(string text);
}

/// <summary>Thread-safe <see cref="ISecretRegistry"/>.</summary>
public sealed class SecretRegistry : ISecretRegistry
{
    public const string Mask = "***";

    private readonly object _gate = new();
    private readonly HashSet<string> _secrets = new(StringComparer.Ordinal);

    // Longest first, so a secret that contains another secret is masked completely. Replaced wholesale on change.
    private volatile string[] _ordered = [];

    public void Register(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) return;
        lock (_gate)
        {
            if (!_secrets.Add(secret)) return;
            _ordered = _secrets.OrderByDescending(s => s.Length).ThenBy(s => s, StringComparer.Ordinal).ToArray();
        }
    }

    public string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        foreach (var secret in _ordered)
            text = text.Replace(secret, Mask, StringComparison.Ordinal);
        return text;
    }

    public bool ContainsSecret(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var secret in _ordered)
            if (text.Contains(secret, StringComparison.Ordinal)) return true;
        return false;
    }
}
