using BackupManager.Core.Scanning;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public class ScanResumePropertyTests
{
    // Feature: local-disk-backup-manager, Property 5: Interrupted scans equal uninterrupted scans
    private const string Root = "/fake/root";

    private static readonly string[] DirNames = ["a", "b", "c", "build", "cache", "docs"];
    private static readonly string[] FileNames = ["f1.txt", "f2.txt", "g.tmp", "h.log", "i.bin"];
    private static readonly string[] PatternPool = ["*.tmp", "build", "cache/**", "docs/*.log"];
    private static readonly DateTime Epoch = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>**Validates: Requirements 2.7**</summary>
    [Property(MaxTest = 200)]
    public bool InterruptedThenResumedScan_YieldsSameIndexAsUninterruptedScan(int seed)
    {
        var rng = new Random(seed);
        var patterns = PatternPool.Where(_ => rng.Next(2) == 0).ToArray();
        var fs = new MemoryScanFileSystem(Root);

        var fileCount = rng.Next(0, 30);
        for (var i = 0; i < fileCount; i++)
        {
            var depth = rng.Next(0, 4);
            var segments = Enumerable.Range(0, depth).Select(_ => DirNames[rng.Next(DirNames.Length)]).ToList();
            segments.Add(FileNames[rng.Next(FileNames.Length)]);
            fs.Files[string.Join('/', segments)] = (rng.Next(0, 200_000), Epoch.AddSeconds(rng.Next(0, 10_000_000)));
        }

        // Both stores start from the same previously indexed state.
        var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var storeFull = new InMemoryFileIndexStore();
        var storeResumed = new InMemoryFileIndexStore();
        ScanRequest Request(ScanCheckpoint? resume = null, Func<ScanCheckpoint, CancellationToken, Task>? onCheckpoint = null) => new()
        {
            VolumeId = 1, VolumeRootPath = Root, Excludes = patterns, Resume = resume, OnCheckpoint = onCheckpoint,
        };

        new FileScanner(fs, storeFull, clock).ScanAsync(Request()).GetAwaiter().GetResult();
        new FileScanner(fs, storeResumed, clock).ScanAsync(Request()).GetAwaiter().GetResult();

        // Change the tree: remove, modify, and add files.
        foreach (var path in fs.Files.Keys.ToList())
        {
            var roll = rng.Next(4);
            if (roll == 0) fs.Files.Remove(path);
            else if (roll == 1) fs.Files[path] = (rng.Next(0, 200_000), fs.Files[path].MTimeUtc.AddSeconds(rng.Next(1, 1000)));
        }
        for (var i = rng.Next(0, 6); i > 0; i--)
        {
            var depth = rng.Next(0, 4);
            var segments = Enumerable.Range(0, depth).Select(_ => DirNames[rng.Next(DirNames.Length)]).ToList();
            segments.Add(FileNames[rng.Next(FileNames.Length)]);
            fs.Files[string.Join('/', segments)] = (rng.Next(0, 200_000), Epoch.AddSeconds(rng.Next(0, 10_000_000)));
        }
        clock.Advance(TimeSpan.FromMinutes(1));

        // Reference: uninterrupted scan, counting its checkpoints to pick an interruption point.
        var checkpoints = 0;
        var full = new FileScanner(fs, storeFull, clock)
            .ScanAsync(Request(onCheckpoint: (_, _) => { checkpoints++; return Task.CompletedTask; })).GetAwaiter().GetResult();
        if (!full.Completed) return false;

        // Interrupt after the k-th checkpoint (k may exceed the count, meaning no interruption), then resume.
        var k = rng.Next(1, checkpoints + 2);
        using var cts = new CancellationTokenSource();
        var seen = 0;
        var interrupted = new FileScanner(fs, storeResumed, clock).ScanAsync(
            Request(onCheckpoint: (_, _) => { if (++seen == k) cts.Cancel(); return Task.CompletedTask; }), cts.Token).GetAwaiter().GetResult();

        if (!interrupted.Completed)
        {
            if (interrupted.Checkpoint is null) return false;
            clock.Advance(TimeSpan.FromMinutes(5));
            var resumed = new FileScanner(fs, storeResumed, clock)
                .ScanAsync(Request(resume: interrupted.Checkpoint)).GetAwaiter().GetResult();
            if (!resumed.Completed) return false;
        }

        return Project(storeFull).SequenceEqual(Project(storeResumed));
    }

    private static List<(string Path, long Size, DateTime MTime, string? Quick, string? Sha, bool Deleted)> Project(InMemoryFileIndexStore store) =>
        store.Snapshot().Select(e => (e.RelPath, e.Size, e.MTimeUtc, e.QuickHash, e.Sha256, e.IsDeleted)).ToList();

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
