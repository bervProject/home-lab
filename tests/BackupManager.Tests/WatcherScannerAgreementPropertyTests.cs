using BackupManager.Core.Scanning;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public class WatcherScannerAgreementPropertyTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fake-watch-root"));

    private static readonly string[] DirNames = ["a", "b", "build", "cache", "docs", "dist", "node_modules", "tmp", ".git", ".hg", ".svn"];
    private static readonly string[] FileNames = ["f1.txt", "g.tmp", "h.log", "keep.log", "important.md", "notes.md", "x.txt", "config"];
    private static readonly string[] ExcludePool = ["*.tmp", "build", "cache/**", "docs/*.log"];
    private static readonly string[] RulePool =
    [
        "*.log", "build/", "/dist", "!keep.log", "node_modules", "docs/*.md", "!important.md",
        "tmp/", "/*.tmp", "# *.txt", "", "   ", "cache", "!build/", "*.md", "!/notes.md",
        ".gitignore", ".ignore", "!.dockerignore",
    ];
    private static readonly string[] IgnoreFileNames = [".dockerignore", ".ignore", ".gitignore"];

    /// <summary>
    /// Feature: scan-ignore-rules, Property 6: Watcher filter agrees with the Scanner
    /// **Validates: Requirements 5.1, 5.2**
    /// </summary>
    [Property(MaxTest = 200)]
    public bool Evaluator_DropsPathIffScannerDoesNotIndexIt(int seed)
    {
        var rng = new Random(seed);
        var skipVcs = rng.Next(2) == 0;
        var respect = rng.Next(2) == 0;
        // The Watcher has no exclude patterns, so the Scanner runs without them here too.
        var fs = new FakeFs(Root);
        var fileCount = rng.Next(1, 30);
        for (var i = 0; i < fileCount; i++)
        {
            var depth = rng.Next(0, 4);
            var segs = Enumerable.Range(0, depth).Select(_ => DirNames[rng.Next(DirNames.Length)]).ToList();
            segs.Add(FileNames[rng.Next(FileNames.Length)]);
            fs.AddFile(string.Join('/', segs), "");
        }
        foreach (var dir in fs.AllDirectories().Append("").Distinct().ToList())
        {
            foreach (var name in IgnoreFileNames)
            {
                if (rng.Next(dir.Length == 0 ? 2 : 4) != 0) continue;
                var lines = Enumerable.Range(0, rng.Next(0, 5)).Select(_ => RulePool[rng.Next(RulePool.Length)]);
                fs.AddFile(dir.Length == 0 ? name : dir + "/" + name, string.Join("\n", lines));
            }
        }

        var store = new InMemoryFileIndexStore();
        var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var result = new FileScanner(fs, store, clock).ScanAsync(new ScanRequest
        {
            VolumeId = 1, VolumeRootPath = Root, Excludes = [], SkipVcs = skipVcs, RespectIgnoreFiles = respect,
        }).GetAwaiter().GetResult();
        if (!result.Completed) return false;

        var indexed = store.Snapshot().Where(e => !e.IsDeleted).Select(e => e.RelPath).ToHashSet(StringComparer.Ordinal);
        var evaluator = new PathSkipEvaluator(Root, skipVcs, respect, fs);

        foreach (var rel in fs.AllFiles())
        {
            var notify = evaluator.ShouldNotify(Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar)));
            // An Ignore_File that is not otherwise skipped always notifies; the Scanner indexes exactly those too.
            if (notify != indexed.Contains(rel)) return false;
        }
        return true;
    }

    private sealed class FakeFs(string root) : IScanFileSystem
    {
        private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
        private static readonly DateTime MTime = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public void AddFile(string rel, string content) => _files[rel] = content;
        public IEnumerable<string> AllFiles() => _files.Keys.ToList();

        public IEnumerable<string> AllDirectories() =>
            _files.Keys.SelectMany(k =>
            {
                var parts = k.Split('/');
                return Enumerable.Range(1, parts.Length - 1).Select(n => string.Join('/', parts.Take(n)));
            }).Distinct();

        private (List<string> Dirs, List<string> Files) Children(string dir)
        {
            var prefix = dir.Length == 0 ? "" : dir + "/";
            var dirs = new SortedSet<string>(StringComparer.Ordinal);
            var files = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var key in _files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
            {
                var rest = key[prefix.Length..];
                var slash = rest.IndexOf('/');
                if (slash < 0) files.Add(rest); else dirs.Add(rest[..slash]);
            }
            return ([.. dirs], [.. files]);
        }

        private string Rel(string path)
        {
            var r = Path.GetRelativePath(root, path).Replace('\\', '/');
            return r == "." ? "" : r;
        }

        public bool DirectoryExists(string path)
        {
            var rel = Rel(path);
            return rel.Length == 0 || AllDirectories().Contains(rel);
        }

        public DateTime? GetFileMTimeUtc(string path) => _files.ContainsKey(Rel(path)) ? MTime : null;

        public IReadOnlyList<FsEntry> ListDirectory(string path)
        {
            var rel = Rel(path);
            var (dirs, files) = Children(rel);
            return dirs.Select(d => new FsEntry(d, true, false, 0, default))
                .Concat(files.Select(f => new FsEntry(f, false, false, 0, MTime)))
                .ToList();
        }

        public Stream OpenRead(string path) =>
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes(_files[Rel(path)]));
    }
}
