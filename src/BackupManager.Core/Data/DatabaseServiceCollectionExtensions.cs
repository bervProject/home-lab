using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Core.Data;

public static class DatabaseServiceCollectionExtensions
{
    /// <summary>Registers the SQLite context factory (WAL, busy timeout) and the single <see cref="IDatabaseWriter"/>.</summary>
    public static IServiceCollection AddBackupManagerDatabase(this IServiceCollection services, string databasePath)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            ForeignKeys = true,
        }.ToString();

        services.AddSingleton<SqliteConnectionSetup>();
        services.AddDbContextFactory<BackupDbContext>((sp, options) => options
            .UseSqlite(connectionString)
            .AddInterceptors(sp.GetRequiredService<SqliteConnectionSetup>()));
        services.AddSingleton<IDatabaseWriter, DatabaseWriter>();
        return services;
    }

    /// <summary>Creates the database directory if needed and applies pending migrations. Call once at startup.</summary>
    public static async Task MigrateBackupManagerDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var factory = services.GetRequiredService<IDbContextFactory<BackupDbContext>>();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var path = db.Database.GetDbConnection().DataSource;
        if (!string.IsNullOrEmpty(path) && Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } dir)
            Directory.CreateDirectory(dir);
        await db.Database.MigrateAsync(cancellationToken);
    }
}
