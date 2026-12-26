using BackupManager.Core.Data;
using BackupManager.Core.Scanning;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Tests;

public sealed class FileScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bm-scan-" + Guid.NewGuid().ToString("N"));
    private readonly CountingFs _fs = new();
    private readonly InMemoryFileIndexStore _store = new();
    private readonly FakeClock _clock = new();

    public FileScannerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private FileScanner Scanner() => new(_fs, _store, _clock);

    private ScanRequest Request(IReadOnlyList<string>? excludes = null, bool follow = false, ScanCheckpoint? resume = null,
        Func<ScanCheckpoint, CancellationToken, Task>? onCheckpoint = null) =>
        new() { VolumeId = 1, VolumeRootPath = _root, Excludes = excludes ?? [], FollowLinks = follow, Resume = resume, OnCheckpoint = onCheckpoint };

    private void Write(string rel, string content = "x")
    {
        var path = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string[] Live() => _store.Snapshot().Where(e => !e.IsDeleted).Select(e => e.RelPath).ToArray();

    [Fact]
    public async Task Records_size_and_mtime_and_applies_excludes()
    {
        Write("a.txt", "hello");
        Write("sub/b.txt", "world!");
        Write("sub/skip.tmp");
        Write("node_modules/x.js");
        Write("logs/deep/y.log");

        var result = await Scanner().ScanAsync(Request(["*.tmp", "node_modules", "logs/**"]));

        Assert.True(result.Completed);
        Assert.Equal(["a.txt", "sub/b.txt"], Live());
        var a = _store.Snapshot().Single(e => e.RelPath == "a.txt");
        Assert.Equal(5, a.Size);
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(_root, "a.txt")), a.MTimeUtc);
        Assert.NotNull(a.QuickHash);
    }

    [Fact]
    public async Task Unchanged_files_keep_hashes_and_are_not_read()
    {
        Write("a.txt", "hello");
        Write("b/c.txt", "world");
        await Scanner().ScanAsync(Request());
        // Pretend the analyzer already computed a full hash.
        var before = _store.Snapshot().Single(e => e.RelPath == "a.txt");
        before.Sha256 = "full";
        await _store.UpsertAsync(1, [before], default);
        _fs.Reads = 0;
        _clock.Advance();

        var result = await Scanner().ScanAsync(Request());

        Assert.Equal(0, _fs.Reads);
        Assert.Equal(0, result.ContentReads);
        var after = _store.Snapshot().Single(e => e.RelPath == "a.txt");
        Assert.Equal("full", after.Sha256);
        Assert.Equal(before.QuickHash, after.QuickHash);
    }

    [Fact]
    public async Task Changed_file_is_rehashed_and_full_hash_cleared()
    {
        Write("a.txt", "hello");
        await Scanner().ScanAsync(Request());
        var first = _store.Snapshot().Single();
        first.Sha256 = "full";
        await _store.UpsertAsync(1, [first], default);
        Write("a.txt", "hello world");
        _clock.Advance();

        var result = await Scanner().ScanAsync(Request());

        Assert.Equal(1, result.ContentReads);
        var now = _store.Snapshot().Single();
        Assert.Null(now.Sha256);
        Assert.NotEqual(first.QuickHash, now.QuickHash);
    }

    [Fact]
    public async Task Removed_and_newly_excluded_files_are_marked_deleted()
    {
        Write("a.txt");
        Write("b.txt");
        Write("c.log");
        await Scanner().ScanAsync(Request());
        File.Delete(Path.Combine(_root, "a.txt"));
        _clock.Advance();

        var result = await Scanner().ScanAsync(Request(["*.log"]));

        Assert.Equal(2, result.MarkedDeleted);
        Assert.Equal(["b.txt"], Live());
    }

    [Fact]
    public async Task Missing_root_marks_nothing_deleted()
    {
        Write("a.txt");
        await Scanner().ScanAsync(Request());
        Directory.Delete(_root, true);
        _clock.Advance();

        var result = await Scanner().ScanAsync(Request());

        Assert.True(result.RootMissing);
        Assert.False(result.Completed);
        Assert.Equal(["a.txt"], Live());
    }

    [Fact]
    public async Task Unreadable_file_records_warning_and_scan_continues()
    {
        Write("a.txt");
        Write("bad.txt");
        Write("z.txt");
        _fs.FailOpen = p => p.EndsWith("bad.txt");

        var result = await Scanner().ScanAsync(Request());

        Assert.True(result.Completed);
        Assert.Equal(["a.txt", "bad.txt", "z.txt"], Live());
        var warning = Assert.Single(result.Warnings);
        Assert.Equal("bad.txt", warning.RelPath);
        Assert.Null(_store.Snapshot().Single(e => e.RelPath == "bad.txt").QuickHash);
    }

    [Fact]
    public async Task Unreadable_directory_keeps_its_indexed_files()
    {
        Write("locked/a.txt");
        Write("open/b.txt");
        await Scanner().ScanAsync(Request());
        _fs.FailList = p => p.EndsWith("locked");
        _clock.Advance();

        var result = await Scanner().ScanAsync(Request());

        Assert.Contains(result.Warnings, w => w.RelPath == "locked");
        Assert.Equal(["locked/a.txt", "open/b.txt"], Live());
    }

    [Fact]
    public async Task Symlinked_directories_are_skipped_by_default()
    {
        Write("real/a.txt");
        var link = Path.Combine(_root, "link");
        try { Directory.CreateSymbolicLink(link, Path.Combine(_root, "real")); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return; } // no symlink privilege

        await Scanner().ScanAsync(Request());
        Assert.Equal(["real/a.txt"], Live());

        _clock.Advance();
        await Scanner().ScanAsync(Request(follow: true));
        Assert.Contains("link/a.txt", Live());
    }

    [Fact]
    public async Task Interrupted_scan_resumes_from_checkpoint_and_matches_full_scan()
    {
        foreach (var rel in new[] { "a.txt", "b/1.txt", "b/c/2.txt", "b/d/3.txt", "e/4.txt", "f.txt" }) Write(rel);

        var expected = new InMemoryFileIndexStore();
        await new FileScanner(new PhysicalScanFileSystem(), expected, _clock).ScanAsync(Request());

        using var cts = new CancellationTokenSource();
        ScanCheckpoint? last = null;
        var interrupted = await Scanner().ScanAsync(Request(onCheckpoint: (cp, _) =>
        {
            last = cp;
            if (cp.LastCompletedDirectory == "b/c") cts.Cancel();
            return Task.CompletedTask;
        }), cts.Token);
        Assert.False(interrupted.Completed);
        Assert.Equal("b/c", last!.LastCompletedDirectory);
        _fs.Reads = 0;

        _clock.Advance();
        var resumed = await Scanner().ScanAsync(Request(resume: last));

        Assert.True(resumed.Completed);
        Assert.Equal(2, _fs.Reads); // only b/d/3.txt and e/4.txt are read; directories up to the checkpoint are skipped
        Assert.Equal(expected.Snapshot().Select(e => (e.RelPath, e.Size, e.QuickHash, e.IsDeleted)),
            _store.Snapshot().Select(e => (e.RelPath, e.Size, e.QuickHash, e.IsDeleted)));
    }

    [Fact]
    public async Task Ef_store_round_trips_scan_results()
    {
        var dbDir = Path.Combine(_root, "..", "bm-scandb-" + Guid.NewGuid().ToString("N"));
        await using var sp = new ServiceCollection().AddBackupManagerDatabase(Path.Combine(dbDir, "t.db")).AddFileScanner().BuildServiceProvider();
        await sp.MigrateBackupManagerDatabaseAsync();
        await sp.GetRequiredService<IDatabaseWriter>().WriteAsync((db, _) =>
        {
            db.Volumes.Add(new Volume { Id = 1, FsUuid = "u", LastSeenAt = DateTime.UtcNow });
            return Task.CompletedTask;
        });
        Write("a.txt", "one");
        Write("b.txt", "two");
        var scanner = new FileScanner(_fs, sp.GetRequiredService<IFileIndexStore>(), _clock);

        await scanner.ScanAsync(Request());
        File.Delete(Path.Combine(_root, "b.txt"));
        _clock.Advance();
        _fs.Reads = 0;
        var second = await scanner.ScanAsync(Request());

        Assert.Equal(0, _fs.Reads);
        Assert.Equal(1, second.MarkedDeleted);
        var rows = await sp.GetRequiredService<IFileIndexStore>().LoadAsync(1, "", default);
        Assert.False(rows["a.txt"].IsDeleted);
        Assert.True(rows["b.txt"].IsDeleted);

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(dbDir, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("*.tmp", "a/b.tmp", false, true)]
    [InlineData("build", "x/build", true, true)]
    [InlineData("docs/*.md", "docs/a.md", false, true)]
    [InlineData("docs/*.md", "docs/sub/a.md", false, false)]
    [InlineData("**/cache/**", "a/cache/z", false, true)]
    [InlineData("tmp/**", "tmp", true, true)]
    [InlineData("*.tmp", "a.txt", false, false)]
    public void Glob_matching(string pattern, string path, bool isDir, bool expected) =>
        Assert.Equal(expected, new GlobMatcher([pattern]).IsExcluded(path, isDir));

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public void Advance() => _now = _now.AddMinutes(1);
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class CountingFs : IScanFileSystem
    {
        private readonly PhysicalScanFileSystem _inner = new();
        public int Reads;
        public Func<string, bool>? FailOpen, FailList;

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public IReadOnlyList<FsEntry> ListDirectory(string path) =>
            FailList?.Invoke(path) == true ? throw new UnauthorizedAccessException("denied") : _inner.ListDirectory(path);

        public Stream OpenRead(string path)
        {
            Reads++;
            return FailOpen?.Invoke(path) == true ? throw new IOException("locked") : _inner.OpenRead(path);
        }
    }
}
