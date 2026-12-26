using BackupManager.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Core.Settings;

/// <summary>
/// EF Core <see cref="ISettingRepository"/> over the <see cref="Setting"/> entity.
/// Reads use a short-lived context. Writes go through <see cref="IDatabaseWriter"/> (single writer).
/// </summary>
public sealed class EfSettingRepository(IDbContextFactory<BackupDbContext> factory, IDatabaseWriter writer) : ISettingRepository
{
    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct);
    }

    public Task SetAsync(string key, string value, CancellationToken ct = default) =>
        writer.WriteAsync(async (db, token) =>
        {
            var existing = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, token);
            if (existing is null) db.Settings.Add(new Setting { Key = key, Value = value });
            else existing.Value = value;
        }, ct);

    public Task<bool> RemoveAsync(string key, CancellationToken ct = default) =>
        writer.WriteAsync(async (db, token) =>
        {
            var existing = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, token);
            if (existing is null) return false;
            db.Settings.Remove(existing);
            return true;
        }, ct);
}
