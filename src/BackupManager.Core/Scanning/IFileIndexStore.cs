using BackupManager.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Core.Scanning;

/// <summary>Persistence used by the scanner. Paths are volume-relative with forward slashes.</summary>
public interface IFileIndexStore
{
    /// <summary>Returns detached copies of all entries (including deleted ones) at or under <paramref name="relPrefix"/>, keyed by RelPath. An empty prefix means the whole volume.</summary>
    Task<Dictionary<string, FileEntry>> LoadAsync(long volumeId, string relPrefix, CancellationToken ct);

    /// <summary>Inserts or updates entries, matched by (VolumeId, RelPath).</summary>
    Task UpsertAsync(long volumeId, IReadOnlyCollection<FileEntry> entries, CancellationToken ct);

    /// <summary>Marks non-deleted entries at or under the prefix whose LastScannedAt is before <paramref name="scanStartedUtc"/> as deleted. Returns the count.</summary>
    Task<int> MarkDeletedNotScannedSinceAsync(long volumeId, string relPrefix, DateTime scanStartedUtc, CancellationToken ct);
}

internal static class FileIndexPaths
{
    public static bool IsUnder(string relPath, string prefix) =>
        prefix.Length == 0 || relPath == prefix || relPath.StartsWith(prefix + "/", StringComparison.Ordinal);

    public static FileEntry Clone(FileEntry e) => new()
    {
        Id = e.Id, VolumeId = e.VolumeId, RelPath = e.RelPath, Size = e.Size, MTimeUtc = e.MTimeUtc,
        QuickHash = e.QuickHash, Sha256 = e.Sha256, LastScannedAt = e.LastScannedAt, IsDeleted = e.IsDeleted,
    };

    public static void CopyInto(FileEntry target, FileEntry source)
    {
        target.Size = source.Size;
        target.MTimeUtc = source.MTimeUtc;
        target.QuickHash = source.QuickHash;
        target.Sha256 = source.Sha256;
        target.LastScannedAt = source.LastScannedAt;
        target.IsDeleted = source.IsDeleted;
    }
}

/// <summary>EF Core implementation. Writes go through the single-writer gate.</summary>
public sealed class EfFileIndexStore(IDbContextFactory<BackupDbContext> factory, IDatabaseWriter writer) : IFileIndexStore
{
    private const int Chunk = 500;

    public async Task<Dictionary<string, FileEntry>> LoadAsync(long volumeId, string relPrefix, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var query = db.FileEntries.AsNoTracking().Where(f => f.VolumeId == volumeId);
        if (relPrefix.Length > 0)
            query = query.Where(f => f.RelPath == relPrefix || f.RelPath.StartsWith(relPrefix + "/"));
        var rows = await query.ToListAsync(ct);
        return rows.Where(r => FileIndexPaths.IsUnder(r.RelPath, relPrefix)).ToDictionary(r => r.RelPath, StringComparer.Ordinal);
    }

    public Task UpsertAsync(long volumeId, IReadOnlyCollection<FileEntry> entries, CancellationToken ct) =>
        writer.WriteAsync(async (db, token) =>
        {
            foreach (var batch in entries.Chunk(Chunk))
            {
                var paths = batch.Select(b => b.RelPath).ToList();
                var existing = await db.FileEntries
                    .Where(f => f.VolumeId == volumeId && paths.Contains(f.RelPath))
                    .ToDictionaryAsync(f => f.RelPath, StringComparer.Ordinal, token);
                foreach (var incoming in batch)
                {
                    if (existing.TryGetValue(incoming.RelPath, out var row))
                        FileIndexPaths.CopyInto(row, incoming);
                    else
                    {
                        var added = FileIndexPaths.Clone(incoming);
                        added.Id = 0;
                        added.VolumeId = volumeId;
                        db.FileEntries.Add(added);
                    }
                }
            }
        }, ct);

    public Task<int> MarkDeletedNotScannedSinceAsync(long volumeId, string relPrefix, DateTime scanStartedUtc, CancellationToken ct) =>
        writer.WriteAsync(async (db, token) =>
        {
            var query = db.FileEntries.Where(f => f.VolumeId == volumeId && !f.IsDeleted && f.LastScannedAt < scanStartedUtc);
            if (relPrefix.Length > 0)
                query = query.Where(f => f.RelPath == relPrefix || f.RelPath.StartsWith(relPrefix + "/"));
            return await query.ExecuteUpdateAsync(s => s.SetProperty(f => f.IsDeleted, true), token);
        }, ct);
}

/// <summary>In-memory implementation for tests and dry runs.</summary>
public sealed class InMemoryFileIndexStore : IFileIndexStore
{
    private readonly object _lock = new();
    private readonly Dictionary<(long Volume, string Path), FileEntry> _rows = [];

    public IReadOnlyList<FileEntry> Snapshot()
    {
        lock (_lock) return _rows.Values.Select(FileIndexPaths.Clone).OrderBy(e => e.RelPath, StringComparer.Ordinal).ToList();
    }

    public Task<Dictionary<string, FileEntry>> LoadAsync(long volumeId, string relPrefix, CancellationToken ct)
    {
        lock (_lock)
            return Task.FromResult(_rows
                .Where(kv => kv.Key.Volume == volumeId && FileIndexPaths.IsUnder(kv.Key.Path, relPrefix))
                .ToDictionary(kv => kv.Key.Path, kv => FileIndexPaths.Clone(kv.Value), StringComparer.Ordinal));
    }

    public Task UpsertAsync(long volumeId, IReadOnlyCollection<FileEntry> entries, CancellationToken ct)
    {
        lock (_lock)
            foreach (var e in entries)
            {
                var clone = FileIndexPaths.Clone(e);
                clone.VolumeId = volumeId;
                _rows[(volumeId, e.RelPath)] = clone;
            }
        return Task.CompletedTask;
    }

    public Task<int> MarkDeletedNotScannedSinceAsync(long volumeId, string relPrefix, DateTime scanStartedUtc, CancellationToken ct)
    {
        var count = 0;
        lock (_lock)
            foreach (var (key, row) in _rows)
                if (key.Volume == volumeId && !row.IsDeleted && row.LastScannedAt < scanStartedUtc && FileIndexPaths.IsUnder(key.Path, relPrefix))
                {
                    row.IsDeleted = true;
                    count++;
                }
        return Task.FromResult(count);
    }
}
