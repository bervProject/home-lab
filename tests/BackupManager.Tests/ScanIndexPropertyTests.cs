using BackupManager.Core.Scanning;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public class ScanIndexPropertyTests
{
    // Feature: local-disk-backup-manager, Property 3: Scan index matches the filesystem
    private const string Root = "/fake/root";

    private static readonly string[] DirNames = ["a", "b", "c", "build", "cache", "docs"];
    private static readonly string[] FileNames = ["f1.txt", "f2.txt", "g.tmp", "h.log", "i.bin"];
    private static readonly string[] PatternPool = ["*.tmp", "build", "cache/**", "docs/*.log"];

    /// <summary>**Validates: Requirements 2.1, 2.2, 2.6**</summary>
    [Property(MaxTest = 200)]
    public bool ScanIndex_EqualsNonExcludedFiles_AndRemovedFilesAreMarkedDeleted(int seed)
    {
        var rng = new Random(seed);
        var patterns = PatternPool.Where(_ => rng.Next(2) == 0).ToArray();
        var fs = new MemoryScanFileSystem(Root);

        // Random tree: up to 3 levels deep, files with random size and mtime.
        var fileCount = rng.Next(0, 25);
        for (var i = 0; i < fileCount; i++)
        {
            var depth = rng.Next(0, 4);
            var segments = Enumerable.Range(0, depth).Select(_ => DirNames[rng.Next(DirNames.Length)]).ToList();
            segments.Add(FileNames[rng.Next(FileNames.Length)]);
            fs.Files[string.Join('/', segments)] = (rng.Next(0, 200_000), new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(rng.Next(0, 10_000_000)));
        }

        var store = new InMemoryFileIndexStore();
        var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var scanner = new FileScanner(fs, store, clock);
        ScanRequest Request() => new() { VolumeId = 1, VolumeRootPath = Root, Excludes = patterns };

        // First scan: index equals the non-excluded files with size and mtime.
        var first = scanner.ScanAsync(Request()).GetAwaiter().GetResult();
        if (!first.Completed || !IndexMatches(store, fs.Files, patterns)) return false;
        var indexedBefore = store.Snapshot().Select(e => e.RelPath).ToHashSet();

        // Remove a random subset and change some of the rest, then rescan.
        foreach (var path in fs.Files.Keys.ToList())
        {
            var roll = rng.Next(3);
            if (roll == 0) fs.Files.Remove(path);
            else if (roll == 1) fs.Files[path] = (rng.Next(0, 200_000), fs.Files[path].MTimeUtc.AddSeconds(rng.Next(1, 1000)));
        }
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = scanner.ScanAsync(Request()).GetAwaiter().GetResult();
        if (!second.Completed || !IndexMatches(store, fs.Files, patterns)) return false;

        // Every previously indexed file that no longer exists is kept as a deleted entry; excluded files are never indexed.
        var rows = store.Snapshot();
        var removedMarked = indexedBefore.Where(p => !fs.Files.ContainsKey(p)).All(p => rows.Single(r => r.RelPath == p).IsDeleted);
        var noExcludedRows = rows.All(r => !IsExcluded(r.RelPath, patterns));
        return removedMarked && noExcludedRows;
    }

    private static bool IndexMatches(InMemoryFileIndexStore store, Dictionary<string, (long Size, DateTime MTimeUtc)> files, string[] patterns)
    {
        var expected = files.Where(f => !IsExcluded(f.Key, patterns))
            .OrderBy(f => f.Key, StringComparer.Ordinal)
            .Select(f => (f.Key, f.Value.Size, f.Value.MTimeUtc)).ToList();
        var actual = store.Snapshot().Where(e => !e.IsDeleted)
            .Select(e => (e.RelPath, e.Size, e.MTimeUtc)).ToList();
        return expected.SequenceEqual(actual);
    }

    // Independent reference model of the exclude patterns in PatternPool, applied to a file and all its ancestor directories.
    private static bool IsExcluded(string relPath, string[] patterns)
    {
        var s = relPath.Split('/');
        foreach (var p in patterns)
        {
            var hit = p switch
            {
                "*.tmp" => s.Any(x => x.EndsWith(".tmp", StringComparison.Ordinal)),
                "build" => s.Any(x => x == "build"),
                "cache/**" => s.Length >= 2 && s[0] == "cache",
                "docs/*.log" => s.Length == 2 && s[0] == "docs" && s[1].EndsWith(".log", StringComparison.Ordinal),
                _ => throw new InvalidOperationException(p),
            };
            if (hit) return true;
        }
        return false;
    }

    /// <summary>In-memory file system. Keys are root-relative paths with forward slashes.</summary>
    private sealed class MemoryScanFileSystem(string root) : IScanFileSystem
    {
        public readonly Dictionary<string, (long Size, DateTime MTimeUtc)> Files = new(StringComparer.Ordinal);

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
            var (size, _) = Files[Rel(path)];
            return new MemoryStream(new byte[size]);
        }
    }
}
