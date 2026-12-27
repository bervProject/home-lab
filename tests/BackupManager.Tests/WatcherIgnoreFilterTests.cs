using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using BackupManager.Core.Rules;
using BackupManager.Core.Volumes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

/// <summary>
/// Example tests for the Watcher's ignore handling: an event for an ignored path is dropped, a change to an
/// ignore file notifies. Requirements 5.2, 5.3.
/// </summary>
public sealed class WatcherIgnoreFilterTests : IAsyncLifetime
{
    private static readonly WatcherOptions Options = new()
    {
        Debounce = TimeSpan.FromSeconds(10),
        MaxDelay = TimeSpan.FromMinutes(1)
    };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-watch-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new();
    private readonly FakeFactory _factory = new();
    private readonly FakeEnqueuer _enqueuer = new();
    private ServiceProvider _sp = null!;
    private Watcher _watcher = null!;
    private string _root = null!;

    private sealed class FakeVolumes(string mount) : IVolumeProvider
    {
        public Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VolumeInfo>>([new VolumeInfo("uuid-1", "Data", mount, false, 100, 50)]);
    }

    private sealed class FakeEnqueuer : IBackupJobEnqueuer
    {
        public List<long> Enqueued { get; } = [];

        public Task<BackupEnqueueResult> TryEnqueueAsync(long ruleId, JobTrigger trigger, CancellationToken cancellationToken = default)
        {
            lock (Enqueued) Enqueued.Add(ruleId);
            return Task.FromResult(new BackupEnqueueResult(BackupEnqueueStatus.Enqueued, 1));
        }
    }

    private sealed class FakeFactory : IRootWatcherFactory
    {
        public Action<string>? OnChange { get; private set; }

        public IRootWatcher Create(string path, Action<string> onChange)
        {
            OnChange = onChange;
            return new Handle();
        }

        private sealed class Handle : IRootWatcher
        {
            public void Dispose() { }
        }
    }

    public async Task InitializeAsync()
    {
        var mount = Path.Combine(_dir, "vol");
        _root = Path.Combine(mount, "src");
        Directory.CreateDirectory(_root);
        _sp = new ServiceCollection()
            .AddBackupManagerDatabase(Path.Combine(_dir, "test.db"))
            .AddSingleton<TimeProvider>(_clock)
            .AddSingleton<IVolumeProvider>(new FakeVolumes(mount))
            .AddBackupRules()
            .BuildServiceProvider();
        await _sp.MigrateBackupManagerDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        _watcher?.Dispose();
        await _sp.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private async Task StartWatcherAsync(bool skipVcs = true, bool respectIgnore = true)
    {
        var rule = await _sp.GetRequiredService<IBackupRuleService>().CreateAsync(
            new BackupRuleInput("r", [_root], WatchEnabled: true, SkipVcs: skipVcs, RespectIgnoreFiles: respectIgnore));
        Assert.NotNull(rule);
        _watcher = new Watcher(_sp.GetRequiredService<IDbContextFactory<BackupDbContext>>(), _enqueuer, _factory,
            _clock, NullLogger<Watcher>.Instance, Options);
        await _watcher.SyncWatchersAsync();
        Assert.NotNull(_factory.OnChange);
    }

    /// <summary>Raises an event, lets the debounce elapse, and reports whether a Job was enqueued.</summary>
    private bool Fires(params string[] relPaths)
    {
        int before;
        lock (_enqueuer.Enqueued) before = _enqueuer.Enqueued.Count;
        foreach (var p in relPaths)
            _factory.OnChange!(string.IsNullOrEmpty(p) ? p : Path.Combine(_root, p.Replace('/', Path.DirectorySeparatorChar)));
        _clock.Advance(Options.MaxDelay + TimeSpan.FromSeconds(1));
        lock (_enqueuer.Enqueued) return _enqueuer.Enqueued.Count > before;
    }

    private void Write(string rel, string content = "")
    {
        var full = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    [Fact]
    public async Task Event_for_path_ignored_by_gitignore_is_dropped()
    {
        Write(".gitignore", "build/\n*.log\n");
        await StartWatcherAsync();

        Assert.False(Fires("build/out.dll"));
        Assert.False(Fires("app.log"));
        Assert.True(Fires("app.cs"));
    }

    [Fact]
    public async Task Event_inside_vcs_folder_is_dropped()
    {
        await StartWatcherAsync();

        Assert.False(Fires(".git/index"));
        Assert.True(Fires("readme.md"));
    }

    [Fact]
    public async Task Ignored_paths_still_notify_when_settings_are_off()
    {
        Write(".gitignore", "*.log\n");
        await StartWatcherAsync(skipVcs: false, respectIgnore: false);

        Assert.True(Fires("app.log"));
        Assert.True(Fires(".git/index"));
    }

    [Theory]
    [InlineData(".gitignore")]
    [InlineData(".ignore")]
    [InlineData(".dockerignore")]
    public async Task Change_to_ignore_file_notifies(string name)
    {
        Write(name, "*.log\n");
        await StartWatcherAsync();

        Assert.True(Fires(name));
    }

    [Fact]
    public async Task Change_to_nested_ignore_file_notifies()
    {
        Write("sub/.gitignore", "*.tmp\n");
        await StartWatcherAsync();

        Assert.True(Fires("sub/.gitignore"));
    }

    [Fact]
    public async Task Ignore_file_inside_ignored_directory_is_dropped()
    {
        Write(".gitignore", "vendor/\n");
        Write("vendor/.gitignore", "*.x\n");
        await StartWatcherAsync();

        Assert.False(Fires("vendor/.gitignore"));
    }

    [Fact]
    public async Task Buffer_error_with_empty_path_always_notifies()
    {
        Write(".gitignore", "*\n");
        await StartWatcherAsync();

        Assert.True(Fires(string.Empty));
    }
}
