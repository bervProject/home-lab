namespace BackupManager.Core.Encryption;

/// <summary>The supplied Master_Key does not unwrap the per-file key (Requirement 8.8).</summary>
public sealed class KeyException : Exception
{
    public KeyException(string message) : base(message) { }
}

/// <summary>The encrypted object is malformed, truncated, or was modified.</summary>
public sealed class EncryptedDataException : Exception
{
    public EncryptedDataException(string message, Exception? inner = null) : base(message, inner) { }
}
