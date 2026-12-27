using BackupManager.Core.Data;
using BackupManager.Core.Scanning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackupManager.Core.Jobs;

public sealed record WatcherOptions
{
    /// <summary>Quiet time after the last event before a Job is enqueued.</summary>
    public TimeSpan Debounce { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Upper bound on how long continuous events can postpone the Job.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Interval of the reconciliation scan that catches events the OS watcher missed (Requirement 10.6).</summary>
    public TimeSpan ReconcileInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>How often rules are re-read so deleted, disabled, or changed rules update their watchers.</summary>
    public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Coalesces bursts of change notifications per rule into one callback. The callback fires once the rule has been
/// quiet for <c>debounce</c>, or at <c>maxDelay</c> after the first pending event, whichever comes first.
/// Independent of the OS watcher so it can be tested with a fake <see cref="TimeProvider"/> (Requirement 10.3).
/// </summary>
public sealed class WatchEventDebouncer : IDisposable
{
    private sealed class Pending(ITimer timer, DateTimeOffset firstAt)
    {
        public ITimer Timer { get; } = timer;
        public DateTimeOffset FirstAt { get; } = firstAt;
    }

    private readonly TimeProvider _clock;
    private readonly TimeSpan _debounce;
    private readonly TimeSpan _maxDelay;
    private readonly Action<long> _fire;
    private readonly Dictionary<long, Pending> _pending = [];
    private readonly object _gate = new();
    private bool _disposed;

    public WatchEventDebouncer(TimeProvider clock, TimeSpan debounce, TimeSpan maxDelay, Action<long> fire)
    {
        _clock = clock;
        _debounce = debounce;
        _maxDelay = maxDelay < debounce ? debounce : maxDelay;
        _fire = fire;
    }

    public int PendingCount { get { lock (_gate) return _pending.Count; } }

    /// <summary>Records a file event for the rule and (re)starts its quiet-period timer.</summary>
    public void Notify(long ruleId)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var now = _clock.GetUtcNow();
            var first = now;
            if (_pending.Remove(ruleId, out var old))
            {
                first = old.FirstAt;
                old.Timer.Dispose();
            }
            var wait = _debounce;
            var remaining = first + _maxDelay - now;
            if (remaining < wait) wait = remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;

            var timer = _clock.CreateTimer(_ => Fire(ruleId), null, wait, Timeout.InfiniteTimeSpan);
            _pending[ruleId] = new Pending(timer, first);
        }
    }

    /// <summary>Drops pending events for a rule, for example when it is deleted or disabled.</summary>
    public void Cancel(long ruleId)
    {
        lock (_gate)
        {
            if (_pending.Remove(ruleId, out var p)) p.Timer.Dispose();
        }
    }

    private void Fire(long ruleId)
    {
        lock (_gate)
        {
            if (_disposed || !_pending.Remove(ruleId, out var p)) return;
            p.Timer.Dispose();
        }
        _fire(ruleId);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var p in _pending.Values) p.Timer.Dispose();
            _pending.Clear();
        }
    }
}

/// <summary>One OS watch on a directory tree. Disposing stops it.</summary>
public interface IRootWatcher : IDisposable;

public interface IRootWatcherFactory
{
    /// <summary>Starts watching <paramref name="path"/> recursively and calls <paramref name="onChange"/> with the full event path for each event (the new path for renames, an empty string for buffer errors).</summary>
    IRootWatcher Create(string path, Action<string> onChange);
}

public sealed class FileSystemRootWatcherFactory : IRootWatcherFactory
{
    public IRootWatcher Create(string path, Action<string> onChange) => new Watch(path, onChange);

    private sealed class Watch : IRootWatcher
    {
        private readonly FileSystemWatcher _fsw;

        public Watch(string path, Action<string> onChange)
        {
            _fsw = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            FileSystemEventHandler h = (_, e) => onChange(e.FullPath);
            _fsw.Changed += h;
            _fsw.Created += h;
            _fsw.Deleted += h;
            _fsw.Renamed += (_, e) => onChange(e.FullPath);
            // Buffer overflow means events were lost; a Job covers whatever changed.
            _fsw.Error += (_, _) => onChange(string.Empty);
            _fsw.EnableRaisingEvents = true;
        }

        public void Dispose() => _fsw.Dispose();
    }
}

/// <summary>
/// Watches the roots of rules with <c>WatchEnabled</c>, coalesces events into one incremental Job per rule (10.3),
/// and runs a periodic reconciliation scan that enqueues a Job for every watched rule (10.6). Watchers are stopped
/// when a rule is deleted or disabled, or its roots change. The enqueue gate prevents duplicate active Jobs (10.5).
/// </summary>
public sealed class Watcher : BackgroundService
{
    private sealed record Active(string Signature, List<IRootWatcher> Watchers);

    private readonly IDbContextFactory<BackupDbContext> _factory;
    private readonly IBackupJobEnqueuer _enqueuer;
    private readonly IRootWatcherFactory _watchers;
    private readonly TimeProvider _clock;
    private readonly ILogger<Watcher> _logger;
    private readonly WatcherOptions _options;
    private readonly WatchEventDebouncer _debouncer;
    private readonly Dictionary<long, Active> _active = [];
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private CancellationToken _stopping;

    public Watcher(
        IDbContextFactory<BackupDbContext> factory,
        IBackupJobEnqueuer enqueuer,
        IRootWatcherFactory watchers,
        TimeProvider clock,
        ILogger<Watcher> logger,
        WatcherOptions? options = null)
    {
        _factory = factory;
        _enqueuer = enqueuer;
        _watchers = watchers;
        _clock = clock;
        _logger = logger;
        _options = options ?? new WatcherOptions();
        _debouncer = new WatchEventDebouncer(clock, _options.Debounce, _options.MaxDelay, id => _ = EnqueueAsync(id));
    }

    /// <summary>Rule ids that currently have running OS watchers.</summary>
    public IReadOnlyCollection<long> WatchedRuleIds
    {
        get { lock (_active) return [.. _active.Keys]; }
    }

    /// <summary>
    /// Reconciles running watchers with the stored rules: starts watchers for newly enabled rules, restarts them when
    /// roots change, and stops them (dropping pending events) for deleted or disabled rules.
    /// </summary>
    public async Task SyncWatchersAsync(CancellationToken ct = default)
    {
        await _syncLock.WaitAsync(ct);
        try
        {
            List<(long Id, string Signature, List<string> Paths, bool SkipVcs, bool Respect)> wanted;
            await using (var db = await _factory.CreateDbContextAsync(ct))
            {
                var rules = await db.BackupRules.AsNoTracking().Where(r => r.WatchEnabled)
                    .Include(r => r.Roots).ThenInclude(r => r.Volume).ToListAsync(ct);
                wanted = [.. rules.Select(r =>
                {
                    var paths = r.Roots
                        .Where(x => !string.IsNullOrEmpty(x.Volume?.MountPath))
                        .Select(x => string.IsNullOrEmpty(x.RelRoot)
                            ? x.Volume!.MountPath!
                            : Path.Combine(x.Volume!.MountPath!, x.RelRoot.Replace('/', Path.DirectorySeparatorChar)))
                        .Distinct().Order().ToList();
                    return (r.Id, string.Join('\n', paths) + $"\n|{r.SkipVcs}|{r.RespectIgnoreFiles}", paths, r.SkipVcs, r.RespectIgnoreFiles);
                })];
            }

            var wantedIds = wanted.Select(w => w.Id).ToHashSet();
            List<long> stale;
            lock (_active) stale = [.. _active.Keys.Where(id => !wantedIds.Contains(id))];
            foreach (var id in stale) Stop(id);

            foreach (var (id, signature, paths, skipVcs, respect) in wanted)
            {
                bool same;
                lock (_active) same = _active.TryGetValue(id, out var cur) && cur.Signature == signature;
                if (same) continue;
                Stop(id);
                Start(id, signature, paths, skipVcs, respect);
            }
        }
        finally { _syncLock.Release(); }
    }

    /// <summary>Enqueues one incremental Job for every watched rule. The enqueue gate skips rules with an active Job.</summary>
    public async Task ReconcileAsync(CancellationToken ct = default)
    {
        List<long> ids;
        await using (var db = await _factory.CreateDbContextAsync(ct))
            ids = await db.BackupRules.AsNoTracking().Where(r => r.WatchEnabled).Select(r => r.Id).ToListAsync(ct);
        foreach (var id in ids) await EnqueueAsync(id, ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        var nextReconcile = _clock.GetUtcNow() + _options.ReconcileInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await SyncWatchersAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogError(ex, "Watcher refresh failed"); }

            if (_clock.GetUtcNow() >= nextReconcile)
            {
                nextReconcile = _clock.GetUtcNow() + _options.ReconcileInterval;
                try { await ReconcileAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogError(ex, "Reconciliation scan failed"); }
            }

            try { await Task.Delay(_options.RefreshInterval, _clock, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public override void Dispose()
    {
        _debouncer.Dispose();
        List<long> ids;
        lock (_active) ids = [.. _active.Keys];
        foreach (var id in ids) Stop(id);
        base.Dispose();
    }

    private void Start(long ruleId, string signature, List<string> paths, bool skipVcs, bool respectIgnore)
    {
        var started = new List<IRootWatcher>();
        foreach (var path in paths)
        {
            try
            {
                if (!Directory.Exists(path)) continue; // volume not mounted; the reconciliation scan and next refresh cover it
                var evaluator = new PathSkipEvaluator(path, skipVcs, respectIgnore);
                started.Add(_watchers.Create(path, eventPath =>
                {
                    bool notify;
                    try { notify = evaluator.ShouldNotify(eventPath); }
                    catch (Exception ex) { _logger.LogDebug(ex, "Skip evaluation failed for {Path}", eventPath); notify = true; }
                    if (notify) _debouncer.Notify(ruleId);
                }));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not watch {Path} for rule {RuleId}", path, ruleId);
            }
        }
        lock (_active) _active[ruleId] = new Active(signature, started);
    }

    private void Stop(long ruleId)
    {
        Active? a;
        lock (_active) { _active.Remove(ruleId, out a); }
        if (a is not null) foreach (var w in a.Watchers) w.Dispose();
        _debouncer.Cancel(ruleId);
    }

    private async Task EnqueueAsync(long ruleId, CancellationToken ct = default)
    {
        try
        {
            if (ct == default) ct = _stopping;
            var result = await _enqueuer.TryEnqueueAsync(ruleId, JobTrigger.Watcher, ct);
            _logger.LogInformation("Rule {RuleId} watcher trigger: {Status}", ruleId, result.Status);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to enqueue watcher Job for rule {RuleId}", ruleId);
        }
        catch (OperationCanceledException) { }
    }
}

public static class WatcherServiceCollectionExtensions
{
    /// <summary>Registers the Watcher. Requires the job engine and the database.</summary>
    public static IServiceCollection AddWatcher(this IServiceCollection services, WatcherOptions? options = null)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddBackupJobEnqueuer();
        services.TryAddSingleton<IRootWatcherFactory, FileSystemRootWatcherFactory>();
        services.TryAddSingleton<Watcher>(sp => new Watcher(
            sp.GetRequiredService<IDbContextFactory<BackupDbContext>>(),
            sp.GetRequiredService<IBackupJobEnqueuer>(),
            sp.GetRequiredService<IRootWatcherFactory>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<Watcher>>(),
            options));
        services.AddHostedService(sp => sp.GetRequiredService<Watcher>());
        return services;
    }
}
