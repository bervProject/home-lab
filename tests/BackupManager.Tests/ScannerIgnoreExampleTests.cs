using BackupManager.Core.Data;
using BackupManager.Core.Scanning;

namespace BackupManager.Tests;

/// <summary>Example and edge tests for Scanner ignore handling. Uses the in-memory index store only.</summary>
public sealed class ScannerIgnoreExampleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bm-ign-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingFs _fs = new();
    private readonly InMemoryFileIndexStore _store = new();
    private readonly Clock _clock = new();

    public ScannerIgnoreExampleTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private Task<ScanResult> Scan(bool skipVcs = true, bool respectIgnore = true) =>
        new FileScanner(_fs, _store, _clock).ScanAsync(new ScanRequest
        {
            VolumeId = 1, VolumeRootPath = _root, SkipVcs = skipVcs, RespectIgnoreFiles = respectIgnore,
        });

    private void Write(string rel, string content = "x")
    {
        var path = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string[] Live() => _store.Snapshot().Where(e => !e.IsDeleted).Select(e => e.RelPath).Order(StringComparer.Ordinal).ToArray();

    private static bool IsIgnoreFile(string path) =>
        SkipFilter.IgnoreFileNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);

    // Requirements 1.3 and 2.10
    [Fact]
    public async Task Settings_off_index_vcs_folders_and_ignored_files()
    {
        Write(".gitignore", "*.log\nbuild/\n");
        Write("a.log");
        Write("build/out.bin");
        Write(".git/config");
        Write("src/b.txt");

        await Scan(skipVcs: false, respectIgnore: false);

        Assert.Equal([".git/config", ".gitignore", "a.log", "build/out.bin", "src/b.txt"], Live());
    }

    [Fact]
    public async Task Skip_vcs_off_alone_indexes_vcs_folder_but_still_applies_ignore_rules()
    {
        Write(".gitignore", "*.log\n");
        Write("a.log");
        Write(".git/HEAD");

        await Scan(skipVcs: false, respectIgnore: true);

        Assert.Equal([".git/HEAD", ".gitignore"], Live());
    }

    [Fact]
    public async Task Respect_ignore_off_alone_still_skips_vcs_folders()
    {
        Write(".gitignore", "*.log\n");
        Write("a.log");
        Write(".git/HEAD");

        await Scan(skipVcs: true, respectIgnore: false);

        Assert.Equal([".gitignore", "a.log"], Live());
    }

    // Requirement 3.2
    [Fact]
    public async Task Gitignore_file_itself_is_indexed_when_no_rule_matches_it()
    {
        Write(".gitignore", "*.log\nbuild/\n");
        Write(".dockerignore", "tmp\n");
        Write("sub/.ignore", "*.bak\n");
        Write("a.log");
        Write("sub/c.txt");

        await Scan();

        Assert.Equal([".dockerignore", ".gitignore", "sub/.ignore", "sub/c.txt"], Live());
    }

    // Requirement 2.13
    [Fact]
    public async Task Negation_below_an_ignored_directory_does_not_re_include_and_directory_is_not_listed()
    {
        Write(".gitignore", "build/\n");
        Write("build/.gitignore", "!keep.txt\n");
        Write("build/keep.txt");
        Write("build/other.txt");
        Write("src/a.txt");

        await Scan();

        Assert.Equal([".gitignore", "src/a.txt"], Live());
        Assert.DoesNotContain(_fs.Listed, p => Path.GetFileName(p) == "build");
        Assert.DoesNotContain(_fs.Opened, p => p.Contains("build"));
    }

    [Fact]
    public async Task Negation_for_a_file_inside_an_ignored_directory_pattern_in_same_file_does_not_re_include()
    {
        Write(".gitignore", "build/\n!build/keep.txt\n");
        Write("build/keep.txt");

        await Scan();

        Assert.Equal([".gitignore"], Live());
    }

    // Requirement 2.12
    [Fact]
    public async Task Each_ignore_file_is_opened_once_per_scan()
    {
        Write(".gitignore", "*.log\n");
        Write(".ignore", "*.tmp\n");
        Write(".dockerignore", "*.bak\n");
        Write("a/.gitignore", "*.x\n");
        Write("a/b/.gitignore", "*.y\n");
        Write("a/b/file.txt");
        Write("a/file.txt");
        await Scan();

        // Second scan: unchanged files are not re-hashed, so every open of an ignore file is a rule read.
        _clock.Advance();
        _fs.Opened.Clear();
        await Scan();

        var opens = _fs.Opened.Where(IsIgnoreFile).GroupBy(p => p).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(5, opens.Count);
        Assert.All(opens, kv => Assert.Equal(1, kv.Value));
    }

    [Fact]
    public async Task Ignore_files_are_not_opened_when_respect_ignore_is_off_on_a_rescan()
    {
        Write(".gitignore", "*.log\n");
        await Scan(respectIgnore: false);
        _clock.Advance();
        _fs.Opened.Clear();

        await Scan(respectIgnore: false);

        Assert.Empty(_fs.Opened);
    }

    // Requirement 3.3
    [Fact]
    public async Task Unreadable_ignore_file_warns_with_its_path_and_scan_continues_without_its_rules()
    {
        Write(".gitignore", "*.log\n");
        Write("a.log");
        Write("b.txt");
        Write("sub/c.txt");
        _fs.FailOpen = p => Path.GetFileName(p) == ".gitignore";

        var result = await Scan();

        Assert.True(result.Completed);
        Assert.Contains(result.Warnings, w => w.RelPath == ".gitignore" && w.Message.Contains("Ignore file", StringComparison.Ordinal));
        // Rules from the unreadable file are not applied, so a.log is indexed.
        Assert.Equal([".gitignore", "a.log", "b.txt", "sub/c.txt"], Live());
    }

    [Fact]
    public async Task Unreadable_nested_ignore_file_does_not_affect_other_directories_rules()
    {
        Write(".gitignore", "*.log\n");
        Write("sub/.gitignore", "*.txt\n");
        Write("a.log");
        Write("sub/c.txt");
        Write("sub/d.log");
        _fs.FailOpen = p => p.EndsWith(Path.Combine("sub", ".gitignore"), StringComparison.Ordinal);

        var result = await Scan();

        Assert.Contains(result.Warnings, w => w.RelPath == "sub/.gitignore");
        // Root rule still applies inside sub; the unreadable sub rule does not.
        Assert.Equal([".gitignore", "sub/.gitignore", "sub/c.txt"], Live());
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public void Advance() => _now = _now.AddMinutes(1);
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class RecordingFs : IScanFileSystem
    {
        private readonly PhysicalScanFileSystem _inner = new();
        public readonly List<string> Listed = [];
        public readonly List<string> Opened = [];
        public Func<string, bool>? FailOpen;

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public IReadOnlyList<FsEntry> ListDirectory(string path)
        {
            Listed.Add(path);
            return _inner.ListDirectory(path);
        }

        public Stream OpenRead(string path)
        {
            Opened.Add(path);
            return FailOpen?.Invoke(path) == true ? throw new IOException("locked") : _inner.OpenRead(path);
        }
    }
}
