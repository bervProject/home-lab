using System.Text;
using BackupManager.Core.Scanning;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public class ScanRescanNewlySkippedPropertyTests
{
    private const string Root = "/fake/root";

    private static readonly string[] DirNames = ["a", "b", "c", "build", "node_modules", ".git"];
    private static readonly string[] FileNames = ["f1.txt", "f2.txt", "g.tmp", "h.log", "i.bin"];
    private static readonly DateTime Epoch = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Feature: scan-ignore-rules, Property 4: Rescan removes newly skipped entries.
    /// A tree is scanned with no ignore files and VCS folders indexed, then Ignore_Files are added and the tree is
    /// rescanned with both skip settings on. Entries the new configuration skips are marked deleted, all others stay.
    /// The expected set comes from an independent path-based model of the generated rules.
    /// **Validates: Requirements 4.1**
    /// </summary>
    [Property(MaxTest = 200)]
    public bool Rescan_Marks_Exactly_Newly_Skipped_Entries_Deleted(int seed)
    {
        var rng = new Random(seed);
        var fs = new MemoryScanFileSystem(Root);

        for (var i = rng.Next(0, 30); i > 0; i--)
        {
            var segments = Enumerable.Range(0, rng.Next(0, 4)).Select(_ => DirNames[rng.Next(DirNames.Length)]).ToList();
            segments.Add(FileNames[rng.Next(FileNames.Length)]);
            fs.Files[string.Join('/', segments)] = (rng.Next(0, 5_000), Epoch.AddSeconds(rng.Next(0, 10_000_000)), null);
        }

        var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var store = new InMemoryFileIndexStore();
        var scanner = new FileScanner(fs, store, clock);

        // First scan: no ignore files, VCS folders indexed.
        var first = scanner.ScanAsync(new ScanRequest { VolumeId = 1, VolumeRootPath = Root, SkipVcs = false }).GetAwaiter().GetResult();
        if (!first.Completed) return false;

        // Add Ignore_Files: a root .gitignore with a random subset of rules, and an optional one under "a".
        var rootRules = new[] { "*.tmp", "build/", "node_modules" }.Where(_ => rng.Next(2) == 0).ToList();
        var nestedLog = rng.Next(2) == 0;
        var ignoreText = string.Join("\n", rootRules);
        fs.Files[".gitignore"] = (ignoreText.Length, Epoch, Encoding.UTF8.GetBytes(ignoreText));
        if (nestedLog)
            fs.Files["a/.gitignore"] = (6, Epoch, Encoding.UTF8.GetBytes("*.log\n"));

        clock.Advance(TimeSpan.FromMinutes(1));
        var second = scanner.ScanAsync(new ScanRequest { VolumeId = 1, VolumeRootPath = Root }).GetAwaiter().GetResult();
        if (!second.Completed) return false;

        bool Skipped(string path)
        {
            var parts = path.Split('/');
            var dirs = parts[..^1];
            var name = parts[^1];
            if (dirs.Contains(".git")) return true;
            if (rootRules.Contains("build/") && dirs.Contains("build")) return true;
            if (rootRules.Contains("node_modules") && dirs.Contains("node_modules")) return true;
            if (rootRules.Contains("*.tmp") && name.EndsWith(".tmp", StringComparison.Ordinal)) return true;
            if (nestedLog && dirs.Length > 0 && dirs[0] == "a" && name.EndsWith(".log", StringComparison.Ordinal)) return true;
            return false;
        }

        var entries = store.Snapshot();
        return entries.Count == fs.Files.Count
            && entries.All(e => e.IsDeleted == Skipped(e.RelPath));
    }

    private sealed class MemoryScanFileSystem(string root) : IScanFileSystem
    {
        public readonly Dictionary<string, (long Size, DateTime MTimeUtc, byte[]? Content)> Files = new(StringComparer.Ordinal);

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
            var (size, _, content) = Files[Rel(path)];
            return new MemoryStream(content ?? new byte[size]);
        }
    }
}
