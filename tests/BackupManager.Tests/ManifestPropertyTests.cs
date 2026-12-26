using BackupManager.Core.Planning;
using FsCheck.Xunit;

namespace BackupManager.Tests;

public class ManifestPropertyTests
{
    // Feature: local-disk-backup-manager, Property 12: Manifest completeness and path normalization
    private const string NameChars = "abcXYZ019 _-.é";

    private static string Segment(Random rng)
    {
        var len = rng.Next(1, 8);
        var chars = new char[len];
        for (var i = 0; i < len; i++) chars[i] = NameChars[rng.Next(NameChars.Length)];
        var s = new string(chars);
        return s is "." or ".." ? "f" + s : s;
    }

    private static string Hash(Random rng)
    {
        var b = new byte[32];
        rng.NextBytes(b);
        return Convert.ToHexString(b).ToLowerInvariant();
    }

    /// <summary>**Validates: Requirements 5.4, 14.4**</summary>
    [Property(MaxTest = 200)]
    public bool Manifest_HasOneForwardSlashEntryPerFile_AndRoundTrips(int seed)
    {
        var rng = new Random(seed);
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        var manifest = new Manifest();

        var count = rng.Next(0, 30);
        for (var i = 0; i < count; i++)
        {
            var segments = Enumerable.Range(0, rng.Next(1, 5)).Select(_ => Segment(rng)).ToArray();
            var normalized = string.Join('/', segments);
            if (expected.ContainsKey(normalized)) continue;

            var hash = Hash(rng);
            expected[normalized] = hash;

            // Add with a randomly chosen separator, as the OS-native path may use backslashes.
            var sep = rng.Next(2) == 0 ? "/" : "\\";
            manifest.Add(string.Join(sep, segments), hash);
        }

        var parsed = Manifest.FromJson(manifest.ToJson());

        return manifest.Count == expected.Count
            && manifest.Entries.Count == expected.Count
            && expected.All(kv => manifest.Entries.TryGetValue(kv.Key, out var h) && h == kv.Value)
            && manifest.Entries.Keys.All(k => !k.Contains('\\'))
            && parsed.Equals(manifest)
            && parsed.GetHashCode() == manifest.GetHashCode();
    }
}
