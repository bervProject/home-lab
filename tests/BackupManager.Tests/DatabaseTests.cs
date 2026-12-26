using BackupManager.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Tests;

public sealed class DatabaseTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-db-" + Guid.NewGuid().ToString("N"));
    private ServiceProvider _sp = null!;

    public async Task InitializeAsync()
    {
        _sp = new ServiceCollection()
            .AddBackupManagerDatabase(Path.Combine(_dir, "test.db"))
            .BuildServiceProvider();
        await _sp.MigrateBackupManagerDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _sp.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Database_uses_wal_and_foreign_keys()
    {
        var factory = _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal("wal", await Scalar(db, "PRAGMA journal_mode;"));
        Assert.Equal("1", await Scalar(db, "PRAGMA foreign_keys;"));
    }

    [Fact]
    public async Task Entities_round_trip_with_relations_enums_and_utc_dates()
    {
        var writer = _sp.GetRequiredService<IDatabaseWriter>();
        var at = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        await writer.WriteAsync(async (db, ct) =>
        {
            var vol = new Volume { FsUuid = "uuid-1", Label = "D", LastSeenAt = at };
            var rule = new BackupRule
            {
                Name = "docs", Includes = ["**/*.txt"], Excludes = ["tmp/**"], EncryptionMode = EncryptionMode.ClientSide,
                Roots = [new BackupRuleRoot { Volume = vol, RelRoot = "docs" }],
            };
            var file = new FileEntry { Volume = vol, RelPath = "docs/a.txt", Size = 3, MTimeUtc = at, LastScannedAt = at };
            var job = new Job { Type = JobType.Backup, Rule = rule, Trigger = JobTrigger.Manual, CreatedAt = at };
            job.Items.Add(new JobItem { FileEntry = file, Action = JobItemAction.Upload });
            job.Events.Add(new JobEvent { At = at, Level = JobEventLevel.Warning, Message = "m" });
            db.AddRange(vol, rule, file, job);
            db.Add(new ContentObject { Sha256 = "abc", S3Key = "data/ab/abc", Size = 3, PendingDeleteAt = at });
            db.Add(new UploadSession { ContentSha256 = "abc", UploadId = "u", PartSize = 5, UpdatedAt = at });
            db.Add(new Setting { Key = "k", Value = "v" });
            await Task.CompletedTask;
        });

        var factory = _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>();
        await using var read = await factory.CreateDbContextAsync();
        var rule2 = await read.BackupRules.Include(r => r.Roots).SingleAsync();
        Assert.Equal(["**/*.txt"], rule2.Includes);
        Assert.Equal(EncryptionMode.ClientSide, rule2.EncryptionMode);
        var job2 = await read.Jobs.Include(j => j.Items).Include(j => j.Events).SingleAsync();
        Assert.Equal(JobState.Queued, job2.State);
        Assert.Equal(at, job2.CreatedAt);
        Assert.Equal(DateTimeKind.Utc, job2.CreatedAt.Kind);
        Assert.Single(job2.Items);
        Assert.Single(job2.Events);
        Assert.Equal("Warning", await Scalar(read, "SELECT Level FROM JobEvents;"));
    }

    [Fact]
    public async Task Concurrent_writes_are_serialized_without_lock_errors()
    {
        var writer = _sp.GetRequiredService<IDatabaseWriter>();
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i =>
            writer.WriteAsync((db, _) => { db.Settings.Add(new Setting { Key = $"k{i}", Value = "v" }); return Task.CompletedTask; })));

        var factory = _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(50, await db.Settings.CountAsync());
    }

    [Fact]
    public async Task Failed_write_rolls_back()
    {
        var writer = _sp.GetRequiredService<IDatabaseWriter>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WriteAsync((db, _) =>
        {
            db.Settings.Add(new Setting { Key = "x", Value = "v" });
            throw new InvalidOperationException();
        }));

        var factory = _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>();
        await using var read = await factory.CreateDbContextAsync();
        Assert.Empty(await read.Settings.ToListAsync());
    }

    private static async Task<string?> Scalar(BackupDbContext db, string sql)
    {
        var conn = db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync());
    }
}
