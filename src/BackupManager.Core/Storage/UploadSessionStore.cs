using System.Text.Json;
using BackupManager.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Core.Storage;

/// <summary>Persistence for multipart upload progress (Requirements 6.3, 6.4).</summary>
public interface IUploadSessionStore
{
    Task<UploadSessionState?> FindAsync(string contentSha256, CancellationToken ct);
    Task<UploadSessionState> CreateAsync(string contentSha256, string uploadId, long partSize, CancellationToken ct);
    Task SaveProgressAsync(long sessionId, IReadOnlyList<UploadedPart> parts, CancellationToken ct);
    Task DeleteAsync(long sessionId, CancellationToken ct);
}

public sealed record UploadSessionState(long Id, string ContentSha256, string UploadId, long PartSize, IReadOnlyList<UploadedPart> CompletedParts);

public sealed class EfUploadSessionStore(IDbContextFactory<BackupDbContext> factory, IDatabaseWriter writer, TimeProvider? time = null) : IUploadSessionStore
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<UploadSessionState?> FindAsync(string contentSha256, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.UploadSessions.AsNoTracking()
            .Where(s => s.ContentSha256 == contentSha256)
            .OrderByDescending(s => s.Id)
            .FirstOrDefaultAsync(ct);
        return row is null ? null : ToState(row);
    }

    public Task<UploadSessionState> CreateAsync(string contentSha256, string uploadId, long partSize, CancellationToken ct)
        => writer.WriteAsync(async (db, token) =>
        {
            // One session per content hash: drop leftovers from an earlier attempt.
            var old = await db.UploadSessions.Where(s => s.ContentSha256 == contentSha256).ToListAsync(token);
            db.UploadSessions.RemoveRange(old);
            var row = new UploadSession
            {
                ContentSha256 = contentSha256,
                UploadId = uploadId,
                PartSize = partSize,
                CompletedParts = "[]",
                UpdatedAt = _time.GetUtcNow().UtcDateTime,
            };
            db.UploadSessions.Add(row);
            await db.SaveChangesAsync(token);
            return ToState(row);
        }, ct);

    public Task SaveProgressAsync(long sessionId, IReadOnlyList<UploadedPart> parts, CancellationToken ct)
        => writer.WriteAsync(async (db, token) =>
        {
            var row = await db.UploadSessions.FirstOrDefaultAsync(s => s.Id == sessionId, token);
            if (row is null) return;
            row.CompletedParts = JsonSerializer.Serialize(parts);
            row.UpdatedAt = _time.GetUtcNow().UtcDateTime;
        }, ct);

    public Task DeleteAsync(long sessionId, CancellationToken ct)
        => writer.WriteAsync(async (db, token) =>
        {
            var row = await db.UploadSessions.FirstOrDefaultAsync(s => s.Id == sessionId, token);
            if (row is not null) db.UploadSessions.Remove(row);
        }, ct);

    private static UploadSessionState ToState(UploadSession row)
        => new(row.Id, row.ContentSha256, row.UploadId, row.PartSize,
            JsonSerializer.Deserialize<List<UploadedPart>>(row.CompletedParts) ?? []);
}

/// <summary>Non-persistent store for tests and for single-request uploads.</summary>
public sealed class InMemoryUploadSessionStore : IUploadSessionStore
{
    private readonly Dictionary<long, UploadSessionState> _rows = [];
    private long _nextId;

    public Task<UploadSessionState?> FindAsync(string contentSha256, CancellationToken ct)
        => Task.FromResult(_rows.Values.LastOrDefault(s => s.ContentSha256 == contentSha256));

    public Task<UploadSessionState> CreateAsync(string contentSha256, string uploadId, long partSize, CancellationToken ct)
    {
        foreach (var id in _rows.Where(r => r.Value.ContentSha256 == contentSha256).Select(r => r.Key).ToList()) _rows.Remove(id);
        var state = new UploadSessionState(++_nextId, contentSha256, uploadId, partSize, []);
        _rows[state.Id] = state;
        return Task.FromResult(state);
    }

    public Task SaveProgressAsync(long sessionId, IReadOnlyList<UploadedPart> parts, CancellationToken ct)
    {
        if (_rows.TryGetValue(sessionId, out var s)) _rows[sessionId] = s with { CompletedParts = parts.ToList() };
        return Task.CompletedTask;
    }

    public Task DeleteAsync(long sessionId, CancellationToken ct)
    {
        _rows.Remove(sessionId);
        return Task.CompletedTask;
    }
}
