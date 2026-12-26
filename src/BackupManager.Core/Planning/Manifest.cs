using System.Text.Json;
using System.Text.Json.Serialization;

namespace BackupManager.Core.Planning;

/// <summary>
/// Maps each backed-up file's relative path (forward slashes) to its content hash (SHA-256, lowercase hex).
/// Equality is by entry content. Requirements 5.4, 14.4.
/// </summary>
public sealed class Manifest : IEquatable<Manifest>
{
    public const int CurrentVersion = 1;

    private readonly SortedDictionary<string, string> _entries;

    public Manifest() : this(Array.Empty<KeyValuePair<string, string>>()) { }

    public Manifest(IEnumerable<KeyValuePair<string, string>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, hash) in entries)
            Add(path, hash);
    }

    /// <summary>Entries ordered by path (ordinal).</summary>
    public IReadOnlyDictionary<string, string> Entries => _entries;

    public int Count => _entries.Count;

    /// <summary>
    /// Converts a relative path to the manifest form: forward slashes, no leading "./" or "/",
    /// no empty segments. Throws for empty paths, rooted drive paths, or ".." segments.
    /// </summary>
    public static string NormalizePath(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var segments = relativePath.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s != ".")
            .ToArray();
        if (segments.Length == 0)
            throw new ArgumentException("Path is empty.", nameof(relativePath));
        if (segments.Any(s => s == ".."))
            throw new ArgumentException("Path must not contain '..' segments.", nameof(relativePath));
        if (segments[0].Length == 2 && segments[0][1] == ':' && char.IsAsciiLetter(segments[0][0]))
            throw new ArgumentException("Path must be relative.", nameof(relativePath));
        return string.Join('/', segments);
    }

    /// <summary>Adds or replaces the entry for the path after normalizing it.</summary>
    public void Add(string relativePath, string contentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        _entries[NormalizePath(relativePath)] = contentHash.ToLowerInvariant();
    }

    public bool TryGetHash(string relativePath, out string? hash) =>
        _entries.TryGetValue(NormalizePath(relativePath), out hash);

    /// <summary>The distinct content hashes referenced by this manifest.</summary>
    public IReadOnlySet<string> ReferencedHashes() => _entries.Values.ToHashSet(StringComparer.Ordinal);

    // ---- Serialization ----

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private sealed class Document
    {
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("entries")] public Dictionary<string, string>? Entries { get; set; }
    }

    public string ToJson()
    {
        var doc = new Document { Version = CurrentVersion, Entries = new Dictionary<string, string>(_entries) };
        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public static Manifest FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        Document? doc;
        try
        {
            doc = JsonSerializer.Deserialize<Document>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new FormatException("Manifest JSON is invalid.", ex);
        }
        if (doc?.Entries is null)
            throw new FormatException("Manifest JSON has no entries.");
        if (doc.Version != CurrentVersion)
            throw new FormatException($"Unsupported manifest version {doc.Version}.");
        try
        {
            return new Manifest(doc.Entries);
        }
        catch (ArgumentException ex)
        {
            throw new FormatException("Manifest JSON contains an invalid entry.", ex);
        }
    }

    public byte[] ToUtf8Bytes() => System.Text.Encoding.UTF8.GetBytes(ToJson());

    public static Manifest FromUtf8Bytes(ReadOnlySpan<byte> utf8) =>
        FromJson(System.Text.Encoding.UTF8.GetString(utf8));

    // ---- Equality ----

    public bool Equals(Manifest? other) =>
        other is not null && _entries.Count == other._entries.Count &&
        _entries.SequenceEqual(other._entries);

    public override bool Equals(object? obj) => Equals(obj as Manifest);

    public override int GetHashCode()
    {
        var h = new HashCode();
        foreach (var (k, v) in _entries) { h.Add(k, StringComparer.Ordinal); h.Add(v, StringComparer.Ordinal); }
        return h.ToHashCode();
    }
}
