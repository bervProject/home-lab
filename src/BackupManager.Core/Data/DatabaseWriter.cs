using Microsoft.EntityFrameworkCore;

namespace BackupManager.Core.Data;

/// <summary>
/// Single-writer gate. All writes go through <see cref="WriteAsync{T}"/>, which serializes them in-process and
/// runs each in one short transaction. Reads use <see cref="IDbContextFactory{TContext}"/> directly and
/// proceed concurrently under WAL.
/// </summary>
public interface IDatabaseWriter
{
    /// <summary>Runs <paramref name="work"/> in a transaction and commits. Keep the delegate short: no network or file I/O.</summary>
    Task<T> WriteAsync<T>(Func<BackupDbContext, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default);
}

public static class DatabaseWriterExtensions
{
    public static Task WriteAsync(this IDatabaseWriter writer, Func<BackupDbContext, CancellationToken, Task> work, CancellationToken cancellationToken = default)
        => writer.WriteAsync<object?>(async (db, ct) => { await work(db, ct); return null; }, cancellationToken);
}

public sealed class DatabaseWriter(IDbContextFactory<BackupDbContext> factory) : IDatabaseWriter, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<T> WriteAsync<T>(Func<BackupDbContext, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var result = await work(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
