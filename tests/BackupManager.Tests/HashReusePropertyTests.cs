using BackupManager.Core.Scanning;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public class HashReusePropertyTests
{
    // Feature: local-disk-backup-manager, Property 4: Unchanged files are not re-hashed
    private const string Root = "/fake/root";

    private static readonly string[] DirNames = ["a", "b", "c", "d"];

    /// <summary>**Validates: Requirements 2.4**</summary>
    [Property(MaxTest = 200)]
    public bool UnchangedFiles_KeepStoredHashes_AndAreNotRead(int seed)
    {
        var rng = new Random(seed);
        var fs = new CountingScanFileSystem(Root);
        var baseTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var fileCount = rng.Next(1, 25);
        for (var i = 0; i < fileCount; i++)
        {
            var depth = rng.Next(0, 4);
            var segments = Enumerable.Range(0, depth).Select(_ => DirNames[rng.Next(DirNames.Length)]).ToList();
            segments.Add($"f{i}.dat");
            fs.Files[string.Join('/', segments)] = (rng.Next(0, 200_000), baseTime.AddSeconds(rng.Next(0, 10_000_000)));
        }

        var store = new InMemoryFileIndexStore();
        var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var scanner = new FileScanner(fs, store, clock);
        ScanRequest Request() => new() { VolumeId = 1, VolumeRootPath = Root };

        var first = scanner.ScanAsync(Request()).GetAwaiter().GetResult();
        if (!first.Completed || first.ContentReads != fs.Files.Count) return false;

        // Simulate the duplicate analyzer filling in full hashes.
        var loaded = store.LoadAsync(1, "", default).GetAwaiter().GetResult();
        foreach (var e in loaded.Values) e.Sha256 = "sha-" + e.RelPath;
        store.UpsertAsync(1, loaded.Values.ToList(), default).GetAwaiter().GetResult();
        var before = store.Snapshot().ToDictionary(e => e.RelPath, StringComparer.Ordinal);

        // Change some files (size or mtime), add some new ones, leave the rest untouched.
        var changed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in fs.Files.Keys.ToList())
        {
            var (size, mtime) = fs.Files[path];
            switch (rng.Next(4))
            {
                case 0: fs.Files[path] = (size + rng.Next(1, 1000), mtime); changed.Add(path); break;
                case 1: fs.Files[path] = (size, mtime.AddSeconds(rng.Next(1, 1000))); changed.Add(path); break;
            }
        }
        for (var i = 0; i < rng.Next(0, 4); i++)
        {
            var path = $"new{i}.dat";
            fs.Files[path] = (rng.Next(0, 1000), baseTime);
            changed.Add(path);
        }

        fs.Opened.Clear();
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = scanner.ScanAsync(Request()).GetAwaiter().GetResult();
        if (!second.Completed) return false;

        var unchanged = fs.Files.Keys.Where(p => !changed.Contains(p)).ToList();
        var after = store.Snapshot().ToDictionary(e => e.RelPath, StringComparer.Ordinal);

        var noReadsOfUnchanged = fs.Opened.All(changed.Contains);
        var readsMatch = second.ContentReads == changed.Count && fs.Opened.Count == changed.Count;
        var hashesKept = unchanged.All(p =>
            after[p].QuickHash == before[p].QuickHash && after[p].Sha256 == before[p].Sha256 && !after[p].IsDeleted);
        return noReadsOfUnchanged && readsMatch && hashesKept;
    }

    /// <summary>**Validates: Requirements 2.4**</summary>
    [Property(MaxTest = 100)]
    public bool RescanOfUntouchedTree_PerformsZeroContentReads(int seed)
    {
        var rng = new Random(seed);
        var fs = new CountingScanFileSystem(Root);
        for (var i = 0; i < rng.Next(0, 20); i++)
            fs.Files[$"{DirNames[rng.Next(DirNames.Length)]}/f{i}.dat"] = (rng.Next(0, 150_000), new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(rng.Next(0, 1_000_000)));

        var store = new InMemoryFileIndexStore();
        var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var scanner = new FileScanner(fs, store, clock);
        ScanRequest Request() => new() { VolumeId = 1, VolumeRootPath = Root };

        scanner.ScanAsync(Request()).GetAwaiter().GetResult();
        var before = store.Snapshot();
        fs.Opened.Clear();
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = scanner.ScanAsync(Request()).GetAwaiter().GetResult();
        var after = store.Snapshot();

        return second.Completed && second.ContentReads == 0 && second.FilesHashed == 0 && fs.Opened.Count == 0
            && before.Select(e => (e.RelPath, e.QuickHash, e.Sha256)).SequenceEqual(after.Select(e => (e.RelPath, e.QuickHash, e.Sha256)));
    }

    /// <summary>In-memory file system that records every path opened for reading.</summary>
    private sealed class CountingScanFileSystem(string root) : IScanFileSystem
    {
        public readonly Dictionary<string, (long Size, DateTime MTimeUtc)> Files = new(StringComparer.Ordinal);
        public readonly List<string> Opened = [];

        private string Rel(string path)
        {
            var p = path.Replace('\\', '/');
            return p == root ? "" : p[(root.Length + 1)..];
        }

        public bool DirectoryExists(string path)
        {
            var rel = Rel(path);
            return rel.Length == 0 || Files.Keys.Any(k => k.StartsWith(rel + "/", StringComparison.Ordinal));
        }

        public IReadOnlyList<FsEntry> ListDirectory(string path)
        {
            var rel = Rel(path);
            var prefix = rel.Length == 0 ? "" : rel + "/";
            var result = new List<FsEntry>();
            var dirs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, meta) in Files)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var rest = key[prefix.Length..];
                var slash = rest.IndexOf('/');
                if (slash < 0) result.Add(new FsEntry(rest, false, false, meta.Size, meta.MTimeUtc));
                else if (dirs.Add(rest[..slash])) result.Add(new FsEntry(rest[..slash], true, false, 0, default));
            }
            return result;
        }

        public Stream OpenRead(string path)
        {
            var rel = Rel(path);
            Opened.Add(rel);
            return new MemoryStream(new byte[Files[rel].Size]);
        }
    }
}
