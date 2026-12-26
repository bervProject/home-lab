using BackupManager.Core.Data;
using BackupManager.Core.Rules;
using BackupManager.Core.Volumes;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Tests;

/// <summary>
/// Feature: local-disk-backup-manager, Property 9: Backup rule round trip and validation.
/// **Validates: Requirements 4.1, 4.2**
/// </summary>
public sealed class BackupRuleRoundTripPropertyTests : IDisposable
{
    private static readonly string[] ValidCrons =
        ["0 2 * * *", "*/5 * * * *", "0 0 1 1 *", "30 4 * * MON", "15 10 * * 1-5", "0 0 12 * * *"];
    private static readonly string[] InvalidCrons =
        ["not a cron", "61 * * * *", "* * *", "* * * * * * *", "a b c d e", "99 99 99 99 99", "0 25 * * *", "* * 32 * *", "x"];
    private static readonly string[] Segments = ["docs", "photos", "2024", "a b", "x.y", "data"];
    private static readonly string[] Globs = ["**/*.txt", "*.jpg", "tmp/**", "node_modules/**", "**/.git/**"];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-rule-pbt-" + Guid.NewGuid().ToString("N"));
    private readonly string _mount;
    private readonly ServiceProvider _sp;
    private readonly IBackupRuleService _svc;
    private long _counter;

    private sealed class FakeVolumes(string mount) : IVolumeProvider
    {
        public Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VolumeInfo>>([new VolumeInfo("uuid-1", "Data", mount, false, 100, 50)]);
    }

    public BackupRuleRoundTripPropertyTests()
    {
        _mount = Path.Combine(_dir, "vol");
        Directory.CreateDirectory(_mount);
        _sp = new ServiceCollection()
            .AddBackupManagerDatabase(Path.Combine(_dir, "test.db"))
            .AddSingleton<IVolumeProvider>(new FakeVolumes(_mount))
            .AddBackupRules()
            .BuildServiceProvider();
        _sp.MigrateBackupManagerDatabaseAsync().GetAwaiter().GetResult();
        _svc = _sp.GetRequiredService<IBackupRuleService>();
    }

    public void Dispose()
    {
        _sp.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private BackupRuleInput Build(byte[] rootPicks, byte[] globPicks, string? cron, bool watch, bool catchUp, byte mode, byte prefixPick)
    {
        var n = Interlocked.Increment(ref _counter);
        var roots = (rootPicks ?? []).Take(3).Select((p, i) =>
            Path.Combine(_mount, Segments[p % Segments.Length], "r" + i)).ToList();
        if (roots.Count == 0) roots.Add(Path.Combine(_mount, "docs"));
        var globs = (globPicks ?? []).Take(4).Select(p => Globs[p % Globs.Length]).Distinct().ToList();
        var modes = Enum.GetValues<EncryptionMode>();
        return new BackupRuleInput(
            "rule-" + n, roots, globs, globs.AsEnumerable().Reverse().ToList(), cron, watch, catchUp,
            modes[mode % modes.Length], prefixPick % 2 == 0 ? "" : Segments[prefixPick % Segments.Length] + "/");
    }

    [Property(MaxTest = 100)]
    public bool Valid_rule_saved_then_loaded_is_equal(byte[] rootPicks, byte[] globPicks, byte cronPick, bool noCron,
        bool watch, bool catchUp, byte mode, byte prefixPick)
    {
        var cron = noCron ? null : ValidCrons[cronPick % ValidCrons.Length];
        var input = Build(rootPicks, globPicks, cron, watch, catchUp, mode, prefixPick);

        var saved = _svc.CreateAsync(input).GetAwaiter().GetResult();
        var loaded = _svc.GetAsync(saved.Id).GetAwaiter().GetResult();
        try
        {
            var expectedRoots = input.Roots
                .Select(r => Path.GetRelativePath(_mount, r).Replace('\\', '/')).Distinct().OrderBy(x => x).ToList();
            return loaded is not null
                && loaded.Name == input.Name
                && loaded.Cron == input.Cron
                && loaded.Includes.SequenceEqual(input.Includes!)
                && loaded.Excludes.SequenceEqual(input.Excludes!)
                && loaded.WatchEnabled == input.WatchEnabled
                && loaded.CatchUp == input.CatchUp
                && loaded.EncryptionMode == input.EncryptionMode
                && loaded.DestPrefix == input.DestPrefix
                && loaded.Roots.Select(r => r.RelRoot).OrderBy(x => x).SequenceEqual(expectedRoots);
        }
        finally { _svc.DeleteAsync(saved.Id).GetAwaiter().GetResult(); }
    }

    [Property(MaxTest = 100)]
    public bool Invalid_cron_is_rejected_naming_the_cron_field(byte[] rootPicks, byte cronPick, byte wrongCount, byte kind)
    {
        var cron = (kind % 3) switch
        {
            0 => InvalidCrons[cronPick % InvalidCrons.Length],
            // Wrong number of fields (6 is valid with seconds), made of otherwise-valid tokens.
            1 => string.Join(' ', Enumerable.Repeat("*", new[] { 1, 2, 3, 4, 7, 8 }[wrongCount % 6])),
            _ => "x" + cronPick + " * * * *",
        };
        var input = Build(rootPicks, [], cron, false, false, 0, 0);

        var ex = Assert.Throws<AggregateException>(() => _svc.CreateAsync(input).Wait());
        return ex.InnerException is RuleValidationException { Field: "Cron" }
            && _svc.ListAsync().GetAwaiter().GetResult().Count == 0;
    }
}
