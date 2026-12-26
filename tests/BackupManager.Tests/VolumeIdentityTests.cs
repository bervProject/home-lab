using BackupManager.Core.Data;
using BackupManager.Core.Volumes;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BackupManager.Tests;

public class VolumeIdentityTests
{
    private static VolumeInfo Vol(string id, string mount) => new(id, "L", mount, false, 100, 50);

    [Fact]
    public void Resolve_FollowsNewMountPath()
    {
        var b = new RuleRootBinding("UUID-1", "photos/2024");
        Assert.Equal("D:\\photos\\2024", RuleRootResolver.Resolve(b, [Vol("UUID-1", "D:\\")], '\\'));
        Assert.Equal("/mnt/usb/photos/2024", RuleRootResolver.Resolve(b, [Vol("UUID-1", "/mnt/usb")], '/'));
    }

    [Fact]
    public void Resolve_ReturnsNullWhenVolumeAbsent_AndRootIsMountForEmptyRel()
    {
        Assert.Null(RuleRootResolver.Resolve(new("X", "a"), [Vol("Y", "/mnt/y")], '/'));
        Assert.Equal("/mnt/y", RuleRootResolver.Resolve(new("Y", ""), [Vol("Y", "/mnt/y")], '/'));
    }

    [Fact]
    public async Task SyncAsync_UpdatesMountPathAndLastSeen_ByFsUuid()
    {
        var opts = new DbContextOptionsBuilder<BackupDbContext>().UseSqlite("Data Source=:memory:").Options;
        await using var db = new BackupDbContext(opts);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();

        var t1 = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddDays(1);
        await VolumeRegistry.SyncAsync(db, [Vol("U", "E:\\")], t1);
        await VolumeRegistry.SyncAsync(db, [Vol("U", "F:\\")], t2);

        var row = Assert.Single(await db.Volumes.ToListAsync());
        Assert.Equal("F:\\", row.MountPath);
        Assert.Equal(t2, row.LastSeenAt);

        await VolumeRegistry.SyncAsync(db, [], t2.AddDays(1));
        row = Assert.Single(await db.Volumes.ToListAsync());
        Assert.Null(row.MountPath);
        Assert.Equal(t2, row.LastSeenAt);
    }
}
