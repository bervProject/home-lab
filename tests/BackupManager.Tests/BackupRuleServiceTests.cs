using BackupManager.Core.Data;
using BackupManager.Core.Rules;
using BackupManager.Core.Volumes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Tests;

public sealed class BackupRuleServiceTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-rule-" + Guid.NewGuid().ToString("N"));
    private readonly string _mount;
    private ServiceProvider _sp = null!;
    private IBackupRuleService _svc = null!;

    public BackupRuleServiceTests() => _mount = Path.Combine(_dir, "vol");

    private sealed class FakeVolumes(string mount) : IVolumeProvider
    {
        public Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VolumeInfo>>([new VolumeInfo("uuid-1", "Data", mount, false, 100, 50)]);
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_mount);
        _sp = new ServiceCollection()
            .AddBackupManagerDatabase(Path.Combine(_dir, "test.db"))
            .AddSingleton<IVolumeProvider>(new FakeVolumes(_mount))
            .AddBackupRules()
            .BuildServiceProvider();
        await _sp.MigrateBackupManagerDatabaseAsync();
        _svc = _sp.GetRequiredService<IBackupRuleService>();
    }

    public async Task DisposeAsync()
    {
        await _sp.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private BackupRuleInput Valid(string? cron = "0 2 * * *", string? root = null) => new(
        "docs", [root ?? Path.Combine(_mount, "docs")], ["**/*.txt"], ["tmp/**"], cron, true, true, EncryptionMode.ClientSide, "docs/");

    [Fact]
    public async Task Valid_rule_is_persisted_and_loaded_back()
    {
        var saved = await _svc.CreateAsync(Valid());
        var loaded = await _svc.GetAsync(saved.Id);
        Assert.NotNull(loaded);
        Assert.Equal("0 2 * * *", loaded.Cron);
        Assert.Equal(["**/*.txt"], loaded.Includes);
        Assert.Equal(EncryptionMode.ClientSide, loaded.EncryptionMode);
        Assert.Equal("docs", Assert.Single(loaded.Roots).RelRoot);
    }

    [Theory]
    [InlineData("not a cron")]
    [InlineData("61 * * * *")]
    [InlineData("* * *")]
    public async Task Invalid_cron_is_rejected_naming_the_cron_field(string cron)
    {
        var ex = await Assert.ThrowsAsync<RuleValidationException>(() => _svc.CreateAsync(Valid(cron)));
        Assert.Equal("Cron", ex.Field);
        Assert.Empty(await _svc.ListAsync());
    }

    [Fact]
    public async Task Root_outside_known_volumes_is_rejected_naming_the_root_field()
    {
        var outside = Path.Combine(_dir, "elsewhere", "x");
        var ex = await Assert.ThrowsAsync<RuleValidationException>(() => _svc.CreateAsync(Valid(root: outside)));
        Assert.Equal("Roots[0]", ex.Field);
    }

    [Fact]
    public async Task Delete_removes_rule_and_roots_but_leaves_content_objects()
    {
        var saved = await _svc.CreateAsync(Valid());
        var writer = _sp.GetRequiredService<IDatabaseWriter>();
        await writer.WriteAsync((db, _) =>
        {
            db.ContentObjects.Add(new ContentObject { Sha256 = "abc", S3Key = "k", RefCount = 1 });
            return Task.CompletedTask;
        });

        Assert.True(await _svc.DeleteAsync(saved.Id));

        Assert.Null(await _svc.GetAsync(saved.Id));
        await using var db = await _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>().CreateDbContextAsync();
        Assert.Empty(await db.BackupRuleRoots.ToListAsync());
        var obj = await db.ContentObjects.SingleAsync();
        Assert.Equal(1, obj.RefCount);
        Assert.Null(obj.PendingDeleteAt);
    }
}
