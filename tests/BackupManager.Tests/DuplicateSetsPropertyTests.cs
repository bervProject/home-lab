using System.Security.Cryptography;
using BackupManager.Core.Scanning;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public class DuplicateSetsPropertyTests
{
    // Feature: local-disk-backup-manager, Property 6: Duplicate sets are exactly the equal-content groups
    private static readonly string[] Roots = ["/fake/v1", "/fake/v2"];
    private static readonly string[] DirNames = ["a", "b", "c"];

    /// <summary>**Validates: Requirements 3.2, 3.3, 3.4**</summary>
    [Property(MaxTest = 150)]
    public bool DuplicateSets_EqualReferenceGroupsBySha256(int seed, bool persist)
    {
        var rng = new Random(seed);
        var fs = new ContentScanFileSystem();

        // Content pool. Includes same-size blobs that differ only in the middle, so the quick hash
        // (first and last 64 KB) collides and only the full hash can tell them apart.
        var pool = new List<byte[]>();
        var poolSize = rng.Next(1, 7);
        for (var i = 0; i < poolSize; i++)
        {
            var size = rng.Next(4) switch { 0 => 0, 1 => rng.Next(1, 50), 2 => rng.Next(1, 5000), _ => 3 * FileScanner.QuickHashBytes };
            var data = new byte[size];
            rng.NextBytes(data);
            pool.Add(data);
            if (size == 3 * FileScanner.QuickHashBytes && rng.Next(2) == 0)
            {
                var twin = (byte[])data.Clone();
                twin[size / 2] ^= 0xFF;
                pool.Add(twin);
            }
        }

        var volumeIds = new Dictionary<long, string> { [1] = Roots[0], [2] = Roots[1] };
        var fileCount = rng.Next(0, 25);
        for (var i = 0; i < fileCount; i++)
        {
            var vol = rng.Next(2);
            var depth = rng.Next(0, 3);
            var segments = Enumerable.Range(0, depth).Select(_ => DirNames[rng.Next(DirNames.Length)]).ToList();
            segments.Add($"f{i}.dat");
            fs.Files[(Roots[vol], string.Join('/', segments))] = pool[rng.Next(pool.Count)];
        }

        var store = new InMemoryFileIndexStore();
        var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var scanner = new FileScanner(fs, store, clock);
        foreach (var (id, root) in volumeIds)
            if (!scanner.ScanAsync(new ScanRequest { VolumeId = id, VolumeRootPath = root }).GetAwaiter().GetResult().Completed)
                return false;

        var analyzer = new DuplicateAnalyzer(fs, store);
        var result = analyzer.AnalyzeAsync(new DuplicateAnalysisRequest { VolumeRoots = volumeIds, PersistHashes = persist }).GetAwaiter().GetResult();

        // Reference model: SHA-256 of every file, grouped by hash.
        var expected = fs.Files
            .Select(kv => (Vol: Array.IndexOf(Roots, kv.Key.Root) + 1L, Rel: kv.Key.Rel, Sha: Convert.ToHexStringLower(SHA256.HashData(kv.Value)), Size: (long)kv.Value.Length))
            .GroupBy(f => f.Sha)
            .Where(g => g.Count() > 1)
            .Select(g => Canon(g.Key, g.First().Size, g.Select(f => (f.Vol, f.Rel))))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        var actual = result.Sets
            .Select(s => Canon(s.Sha256, s.Size, s.Files.Select(f => (f.VolumeId, f.RelPath))))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        // No set mixes content.
        var pure = result.Sets.All(s =>
            s.Files.Count >= 2 &&
            s.Files.All(f => Convert.ToHexStringLower(SHA256.HashData(fs.Files[(volumeIds[f.VolumeId], f.RelPath)])) == s.Sha256));

        return expected.SequenceEqual(actual) && pure && result.Warnings.Count == 0;
    }

    private static string Canon(string sha, long size, IEnumerable<(long Vol, string Rel)> files) =>
        $"{sha}|{size}|" + string.Join(";", files.OrderBy(f => f.Vol).ThenBy(f => f.Rel, StringComparer.Ordinal).Select(f => $"{f.Vol}:{f.Rel}"));

    /// <summary>In-memory file system holding real content for several volume roots.</summary>
    private sealed class ContentScanFileSystem : IScanFileSystem
    {
        public readonly Dictionary<(string Root, string Rel), byte[]> Files = [];

        private static (string Root, string Rel) Split(string path)
        {
            var p = path.Replace('\\', '/');
            foreach (var root in Roots)
                if (p == root) return (root, "");
                else if (p.StartsWith(root + "/", StringComparison.Ordinal)) return (root, p[(root.Length + 1)..]);
            throw new DirectoryNotFoundException(path);
        }

        public bool DirectoryExists(string path)
        {
            var (root, rel) = Split(path);
            return rel.Length == 0 || Files.Keys.Any(k => k.Root == root && k.Rel.StartsWith(rel + "/", StringComparison.Ordinal));
        }

        public IReadOnlyList<FsEntry> ListDirectory(string path)
        {
            var (root, rel) = Split(path);
            var prefix = rel.Length == 0 ? "" : rel + "/";
            var result = new List<FsEntry>();
            var dirs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ((r, key), data) in Files)
            {
                if (r != root || !key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var rest = key[prefix.Length..];
                var slash = rest.IndexOf('/');
                if (slash < 0) result.Add(new FsEntry(rest, false, false, data.Length, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
                else if (dirs.Add(rest[..slash])) result.Add(new FsEntry(rest[..slash], true, false, 0, default));
            }
            return result;
        }

        public Stream OpenRead(string path) => new MemoryStream(Files[Split(path)]);
    }
}
