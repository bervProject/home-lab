using System.Text.RegularExpressions;
using BackupManager.Core.Scanning;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public class ScannerIgnoreModelPropertyTests
{
    private const string Root = "/fake/root";

    private static readonly string[] DirNames = ["a", "b", "build", "cache", "docs", "dist", "node_modules", "tmp", ".git", ".hg", ".svn"];
    private static readonly string[] FileNames = ["f1.txt", "g.tmp", "h.log", "keep.log", "important.md", "notes.md", "x.txt", "config"];
    private static readonly string[] ExcludePool = ["*.tmp", "build", "cache/**", "docs/*.log"];
    private static readonly string[] RulePool =
    [
        "*.log", "build/", "/dist", "!keep.log", "node_modules", "docs/*.md", "!important.md",
        "tmp/", "/*.tmp", "# *.txt", "", "   ", "cache", "!build/", "*.md", "!/notes.md",
    ];

    // Same order the Scanner uses: later file wins on a conflict.
    private static readonly string[] IgnoreFileNames = [".dockerignore", ".ignore", ".gitignore"];
    private static readonly string[] VcsNames = [".git", ".hg", ".svn"];

    /// <summary>
    /// Feature: scan-ignore-rules, Property 1: Scanner indexes exactly the reference-model set
    /// **Validates: Requirements 1.1, 1.2, 2.1, 2.2, 2.3, 2.4, 3.1**
    /// </summary>
    [Property(MaxTest = 200)]
    public bool Scanner_IndexesExactlyReferenceModelSet_AndNeverListsSkippedDirectories(int seed)
    {
        var rng = new Random(seed);
        var excludes = ExcludePool.Where(_ => rng.Next(3) == 0).ToArray();
        var skipVcs = rng.Next(2) == 0;
        var respect = rng.Next(2) == 0;

        var fs = new FakeFs(Root);
        var fileCount = rng.Next(0, 30);
        for (var i = 0; i < fileCount; i++)
        {
            var depth = rng.Next(0, 4);
            var segs = Enumerable.Range(0, depth).Select(_ => DirNames[rng.Next(DirNames.Length)]).ToList();
            segs.Add(FileNames[rng.Next(FileNames.Length)]);
            fs.AddFile(string.Join('/', segs), "");
        }

        // Ignore files at the root and in random existing directories.
        var dirs = fs.AllDirectories().Append("").Distinct().ToList();
        foreach (var dir in dirs)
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
            VolumeId = 1, VolumeRootPath = Root, Excludes = excludes, SkipVcs = skipVcs, RespectIgnoreFiles = respect,
        }).GetAwaiter().GetResult();
        if (!result.Completed) return false;

        var model = new Model(fs, excludes, skipVcs, respect);
        model.Walk("", []);

        var actual = store.Snapshot().Where(e => !e.IsDeleted).Select(e => e.RelPath).OrderBy(p => p, StringComparer.Ordinal).ToList();
        var expected = model.Indexed.OrderBy(p => p, StringComparer.Ordinal).ToList();
        if (!expected.SequenceEqual(actual)) return false;

        // ListDirectory is called only on directories the model visits, which excludes every skipped directory.
        return fs.Listed.All(model.Visited.Contains);
    }

    /// <summary>Independent reference model: gitignore semantics for the rule pool, exclude semantics for the pattern pool.</summary>
    private sealed class Model(FakeFs fs, string[] excludes, bool skipVcs, bool respect)
    {
        public readonly List<string> Indexed = [];
        public readonly HashSet<string> Visited = new(StringComparer.Ordinal);

        // Scope = directory that holds ignore files plus their lines in application order.
        public void Walk(string dir, List<(string Dir, List<string> Lines)> scopes)
        {
            Visited.Add(dir);
            var (subDirs, files) = fs.Children(dir);

            if (respect)
            {
                var lines = new List<string>();
                foreach (var name in IgnoreFileNames)
                    if (files.Contains(name))
                        lines.AddRange(fs.Content(Join(dir, name)).Split('\n'));
                scopes = [.. scopes, (dir, lines)];
            }

            foreach (var f in files)
            {
                var path = Join(dir, f);
                if (Skipped(path, f, false, scopes)) continue;
                Indexed.Add(path);
            }
            foreach (var d in subDirs)
            {
                var path = Join(dir, d);
                if (Skipped(path, d, true, scopes)) continue;
                Walk(path, scopes);
            }
        }

        private bool Skipped(string path, string name, bool isDir, List<(string Dir, List<string> Lines)> scopes)
        {
            if (IsExcluded(path, excludes)) return true;
            if (skipVcs && isDir && VcsNames.Contains(name)) return true;
            if (!respect) return false;
            for (var i = scopes.Count - 1; i >= 0; i--)
            {
                var (sdir, lines) = scopes[i];
                var rel = sdir.Length == 0 ? path : path[(sdir.Length + 1)..];
                bool? verdict = null;
                foreach (var raw in lines)
                {
                    var v = LineVerdict(raw, rel, isDir);
                    if (v is not null) verdict = v;
                }
                if (verdict is not null) return verdict.Value;
            }
            return false;
        }
    }

    private static bool? LineVerdict(string raw, string rel, bool isDir)
    {
        var line = raw.TrimEnd(' ', '\r');
        if (line.Length == 0 || line[0] == '#') return null;
        var negate = line[0] == '!';
        if (negate) line = line[1..];
        var dirOnly = line.EndsWith('/');
        if (dirOnly) line = line.TrimEnd('/');
        if (dirOnly && !isDir) return null;
        var anchored = line.StartsWith('/') || line.Contains('/');
        line = line.TrimStart('/');
        var target = anchored ? rel : rel[(rel.LastIndexOf('/') + 1)..];
        var regex = "^" + Regex.Escape(line).Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "$";
        return Regex.IsMatch(target, regex) ? !negate : null;
    }

    private static bool IsExcluded(string relPath, string[] patterns)
    {
        var s = relPath.Split('/');
        foreach (var p in patterns)
        {
            var hit = p switch
            {
                "*.tmp" => s[^1].EndsWith(".tmp", StringComparison.Ordinal),
                "build" => s[^1] == "build",
                "cache/**" => s.Length >= 2 && s[0] == "cache",
                "docs/*.log" => s.Length == 2 && s[0] == "docs" && s[1].EndsWith(".log", StringComparison.Ordinal),
                _ => throw new InvalidOperationException(p),
            };
            if (hit) return true;
        }
        return false;
    }

    private static string Join(string dir, string name) => dir.Length == 0 ? name : dir + "/" + name;

    /// <summary>In-memory file system that records every ListDirectory call.</summary>
    private sealed class FakeFs(string root) : IScanFileSystem
    {
        private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
        public readonly HashSet<string> Listed = new(StringComparer.Ordinal);
        private static readonly DateTime MTime = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public void AddFile(string rel, string content) => _files[rel] = content;
        public string Content(string rel) => _files[rel];

        public IEnumerable<string> AllDirectories() =>
            _files.Keys.SelectMany(k =>
            {
                var parts = k.Split('/');
                return Enumerable.Range(1, parts.Length - 1).Select(n => string.Join('/', parts.Take(n)));
            }).Distinct();

        public (List<string> Dirs, List<string> Files) Children(string dir)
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
            var p = path.Replace('\\', '/');
            return p == root ? "" : p[(root.Length + 1)..];
        }

        public bool DirectoryExists(string path) => true;

        public IReadOnlyList<FsEntry> ListDirectory(string path)
        {
            var rel = Rel(path);
            Listed.Add(rel);
            var (dirs, files) = Children(rel);
            return dirs.Select(d => new FsEntry(d, true, false, 0, default))
                .Concat(files.Select(f => new FsEntry(f, false, false, _files[Join(rel, f)].Length, MTime)))
                .ToList();
        }

        public Stream OpenRead(string path) =>
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes(_files[Rel(path)]));
    }
}
