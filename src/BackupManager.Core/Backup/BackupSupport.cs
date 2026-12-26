using System.Text;
using BackupManager.Core.Data;
using BackupManager.Core.Encryption;
using BackupManager.Core.Jobs;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Core.Backup;

/// <summary>S3 key layout for Manifests: <c>manifest/&lt;rule-id&gt;/&lt;snapshot&gt;.json</c>.</summary>
public static class ManifestKeys
{
    public const string Root = "manifest/";

    public static string RulePrefix(long ruleId) => $"{Root}{ruleId}/";

    /// <summary>Snapshot names are UTC timestamps, so the ordinal maximum key is the newest.</summary>
    public static string ForSnapshot(long ruleId, DateTime utc) => $"{RulePrefix(ruleId)}{utc:yyyyMMddTHHmmssfffZ}.json";

    public static bool TryParseRuleId(string key, out long ruleId)
    {
        ruleId = 0;
        if (!key.StartsWith(Root, StringComparison.Ordinal)) return false;
        var rest = key[Root.Length..];
        var slash = rest.IndexOf('/');
        return slash > 0 && long.TryParse(rest.AsSpan(0, slash), out ruleId);
    }
}

/// <summary>
/// Maps a plaintext SHA-256 to the identity of the Content_Object. For SSE rules the identity is the SHA-256.
/// For client-side encrypted rules it is HMAC-SHA-256 keyed by the Master_Key over the SHA-256 digest, so neither
/// the object name nor the Manifest reveals the content hash (Requirement 8.4).
/// </summary>
public sealed class ContentIdentity
{
    public static ContentIdentity Plain { get; } = new(null);

    private ContentIdentity(byte[]? masterKey) => MasterKey = masterKey;

    public static ContentIdentity Keyed(byte[] masterKey) => new(masterKey);

    public byte[]? MasterKey { get; }
    public bool IsClientSide => MasterKey is not null;

    public string Name(string sha256Hex)
        => MasterKey is null ? sha256Hex.ToLowerInvariant() : ObjectNamer.ComputeHash(Convert.FromHexString(sha256Hex), MasterKey);
}

/// <summary>Builds the <see cref="ContentIdentity"/> for a rule. Client-side rules need the stored Master_Key.</summary>
public sealed class ContentIdentityProvider(Func<CancellationToken, Task<byte[]?>> masterKeySource)
{
    public async Task<ContentIdentity> ForRuleAsync(BackupRule rule, CancellationToken ct)
    {
        if (rule.EncryptionMode != EncryptionMode.ClientSide) return ContentIdentity.Plain;
        var key = await masterKeySource(ct).ConfigureAwait(false)
            ?? throw new NonRetryableJobException($"Backup rule \"{rule.Name}\" uses client-side encryption but no Master_Key is stored.");
        return ContentIdentity.Keyed(key);
    }
}

/// <summary>Takes a consistent copy of the SQLite database for upload (Requirement 14.5).</summary>
public interface IDatabaseSnapshotter
{
    /// <summary>Writes a transactionally consistent copy to <paramref name="destinationPath"/>, which must not exist.</summary>
    Task CreateCopyAsync(string destinationPath, CancellationToken ct);
}

/// <summary>Uses <c>VACUUM INTO</c>, which is consistent with concurrent WAL writers and produces a compact file.</summary>
public sealed class SqliteDatabaseSnapshotter(IDbContextFactory<BackupDbContext> factory) : IDatabaseSnapshotter
{
    public async Task CreateCopyAsync(string destinationPath, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlAsync($"VACUUM INTO {destinationPath}", ct);
    }
}

internal static class BackupPaths
{
    /// <summary>First Manifest path segment for a volume: its identifier with characters outside [A-Za-z0-9._-] replaced.</summary>
    public static string VolumeSegment(string fsUuid)
    {
        var sb = new StringBuilder(fsUuid.Length);
        foreach (var c in fsUuid)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_');
        var s = sb.ToString().Trim('.');
        return s.Length == 0 ? "volume" : s;
    }

    public static string ManifestPath(string fsUuid, string volumeRelPath) => $"{VolumeSegment(fsUuid)}/{volumeRelPath}";
}
