using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace BackupManager.Core.Data;

/// <summary>Design-time factory used by <c>dotnet ef migrations</c>.</summary>
public sealed class BackupDbContextDesignTimeFactory : IDesignTimeDbContextFactory<BackupDbContext>
{
    public BackupDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<BackupDbContext>()
            .UseSqlite("Data Source=design-time.db")
            .Options;
        return new BackupDbContext(options);
    }
}
