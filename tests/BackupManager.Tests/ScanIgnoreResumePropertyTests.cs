using System.Text;
using BackupManager.Core.Scanning;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public class ScanIgnoreResumePropertyTests
{
    private const string Root = "/fake/root";

    private static readonly string[] DirNames = ["a", "b", "c", "build", "node_modules", ".git", ".svn", "docs"];
    private static readonly string[] FileNames = ["f1.txt", "f2.txt", "g.tmp", "h.log", "i.bin", "keep.me"];
    private static readonly string[] IgnoreNames = [".gitignore", ".ignore", ".dockerignore"];
    private static readonly string[] RulePool =
    [
        "*.tmp", "build/", "/docs", "node_modules", "!keep.me", "!*.tmp", "*.log", "# comment", "", "a/**", "/b/*.txt", "!build/", "c",
    ];
    private static readonly string[] ExcludePool = ["*.bin", "docs/*.log"];
    private static readonly DateTime Epoch = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // Feature: scan-ignore-rules, Property 5: Resumed scan matches an uninterrupted scan
    /// <summary>**Validates: Requirements 4.2**</summary>
    [Property(MaxTest = 200)]
    public bool ResumedScan_WithSkipRules_MatchesUninterruptedScan(int seed)
    {
        var rng = new Random(seed);
        var skipVcs = rng.Next(2) == 0;
        var respectIgnore = rng.Next(4) != 0;
        var excludes = ExcludePool.Where(_ => rng.Next(3) == 0).ToArray();
        var fs = new ContentScanFileSystem(Root);

        for (var i = rng.Next(0, 30); i > 0; i--) fs.Put(RandomPath(rng, FileNames), rng);
        // Ignore files at random directories (root always possible).
        for (var i = rng.Next(0, 6); i > 0; i--)
        {
            var depth = rng.Next(0, 3);
            var segments = Enumerable.Range(0, depth).Select(_ => DirNames[rng.Next(DirNames.Length)]).ToList();
            segments.Add(IgnoreNames[rng.Next(IgnoreNames.Length)]);
            var lines = Enumerable.Range(0, rng.Next(0, 6)).Select(_ => RulePool[rng.Next(RulePool.Length)]);
            fs.Put(string.Join('/', segments), rng, string.Join('\n', lines));
        }

        var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var storeFull = new InMemoryFileIndexStore();
        var storeResumed = new InMemoryFileIndexStore();
        ScanRequest Request(bool skip, bool respect, ScanCheckpoint? resume = null, Func<ScanCheckpoint, CancellationToken, Task>? onCheckpoint = null) => new()
        {
            VolumeId = 1, VolumeRootPath = Root, Excludes = excludes, SkipVcs = skip, RespectIgnoreFiles = respect,
            Resume = resume, OnCheckpoint = onCheckpoint,
        };

        // Prior state: everything indexed, so skipped entries must be marked deleted by the final scan.
        new FileScanner(fs, storeFull, clock).ScanAsync(Request(false, false)).GetAwaiter().GetResult();
        new FileScanner(fs, storeResumed, clock).ScanAsync(Request(false, false)).GetAwaiter().GetResult();
        clock.Advance(TimeSpan.FromMinutes(1));

        var checkpoints = 0;
        var full = new FileScanner(fs, storeFull, clock)
            .ScanAsync(Request(skipVcs, respectIgnore, onCheckpoint: (_, _) => { checkpoints++; return Task.CompletedTask; }))
            .GetAwaiter().GetResult();
        if (!full.Completed) return false;

        // Interrupt after the k-th checkpoint (k past the count means no interruption), then resume.
        var k = rng.Next(1, checkpoints + 2);
        using var cts = new CancellationTokenSource();
        var seen = 0;
        var interrupted = new FileScanner(fs, storeResumed, clock).ScanAsync(
            Request(skipVcs, respectIgnore, onCheckpoint: (_, _) => { if (++seen == k) cts.Cancel(); return Task.CompletedTask; }),
            cts.Token).GetAwaiter().GetResult();

        if (!interrupted.Completed)
        {
            if (interrupted.Checkpoint is null) return false;
            clock.Advance(TimeSpan.FromMinutes(5));
            var resumed = new FileScanner(fs, storeResumed, clock)
                .ScanAsync(Request(skipVcs, respectIgnore, resume: interrupted.Checkpoint)).GetAwaiter().GetResult();
            if (!resumed.Completed) return false;
        }

        return Project(storeFull).SequenceEqual(Project(storeResumed));
    }

    private static string RandomPath(Random rng, string[] leafNames)
    {
        var segments = Enumerable.Range(0, rng.Next(0, 4)).Select(_ => DirNames[rng.Next(DirNames.Length)]).ToList();
        segments.Add(leafNames[rng.Next(leafNames.Length)]);
        return string.Join('/', segments);
    }

    private static List<(string Path, bool Deleted)> Project(InMemoryFileIndexStore store) =>
        store.Snapshot().Select(e => (e.RelPath, e.IsDeleted)).ToList();

    private sealed class ContentScanFileSystem(string root) : IScanFileSystem
    {
        private readonly Dictionary<string, (byte[] Content, DateTime MTimeUtc)> _files = new(StringComparer.Ordinal);

        public void Put(string path, Random rng, string? text = null)
        {
            var content = text is null ? new byte[rng.Next(0, 2000)] : Encoding.UTF8.GetBytes(text);
            _files[path] = (content, Epoch.AddSeconds(rng.Next(0, 10_000_000)));
        }

        private string Rel(string path)
        {
            var p = path.Replace('\\', '/');
            return p == root ? "" : p[(root.Length + 1)..];
        }

        public bool DirectoryExists(string path)
        {
            var rel = Rel(path);
            return rel.Length == 0 || _files.Keys.Any(k => k.StartsWith(rel + "/", StringComparison.Ordinal));
        }

        public IReadOnlyList<FsEntry> ListDirectory(string path)
        {
            var rel = Rel(path);
            var prefix = rel.Length == 0 ? "" : rel + "/";
            var result = new List<FsEntry>();
            var dirs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, meta) in _files)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var rest = key[prefix.Length..];
                var slash = rest.IndexOf('/');
                if (slash < 0) result.Add(new FsEntry(rest, false, false, meta.Content.Length, meta.MTimeUtc));
                else if (dirs.Add(rest[..slash])) result.Add(new FsEntry(rest[..slash], true, false, 0, default));
            }
            return result;
        }

        public Stream OpenRead(string path) => new MemoryStream(_files[Rel(path)].Content);
    }
}
