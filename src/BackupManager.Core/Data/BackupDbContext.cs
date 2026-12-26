using Microsoft.EntityFrameworkCore;

namespace BackupManager.Core.Data;

public class BackupDbContext(DbContextOptions<BackupDbContext> options) : DbContext(options)
{
    public DbSet<Volume> Volumes => Set<Volume>();
    public DbSet<FileEntry> FileEntries => Set<FileEntry>();
    public DbSet<BackupRule> BackupRules => Set<BackupRule>();
    public DbSet<BackupRuleRoot> BackupRuleRoots => Set<BackupRuleRoot>();
    public DbSet<ContentObject> ContentObjects => Set<ContentObject>();
    public DbSet<UploadSession> UploadSessions => Set<UploadSession>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<JobItem> JobItems => Set<JobItem>();
    public DbSet<JobEvent> JobEvents => Set<JobEvent>();
    public DbSet<Setting> Settings => Set<Setting>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // SQLite has no native date type. Store UTC DateTime and always read back as UTC.
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
        configurationBuilder.Properties<Enum>().HaveConversion<string>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Volume>(e =>
        {
            e.Property(v => v.FsUuid).IsRequired();
            e.HasIndex(v => v.FsUuid).IsUnique();
        });

        modelBuilder.Entity<FileEntry>(e =>
        {
            e.Property(f => f.RelPath).IsRequired();
            e.HasOne(f => f.Volume).WithMany(v => v.Files).HasForeignKey(f => f.VolumeId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(f => new { f.VolumeId, f.RelPath }).IsUnique();
            e.HasIndex(f => f.Size);
            e.HasIndex(f => f.Sha256);
        });

        modelBuilder.Entity<BackupRule>(e =>
        {
            e.Property(r => r.Name).IsRequired();
            e.HasIndex(r => r.Name).IsUnique();
        });

        modelBuilder.Entity<BackupRuleRoot>(e =>
        {
            e.HasKey(r => new { r.RuleId, r.VolumeId, r.RelRoot });
            e.HasOne(r => r.Rule).WithMany(r => r.Roots).HasForeignKey(r => r.RuleId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(r => r.Volume).WithMany(v => v.RuleRoots).HasForeignKey(r => r.VolumeId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ContentObject>(e =>
        {
            e.HasKey(c => c.Sha256);
            e.Property(c => c.S3Key).IsRequired();
            e.HasIndex(c => c.PendingDeleteAt);
        });

        modelBuilder.Entity<UploadSession>(e =>
        {
            e.Property(u => u.ContentSha256).IsRequired();
            e.HasIndex(u => u.ContentSha256);
        });

        modelBuilder.Entity<Job>(e =>
        {
            // Deleting a rule keeps its job history (Requirement 4.5 keeps S3 objects; history is harmless to keep).
            e.HasOne(j => j.Rule).WithMany(r => r.Jobs).HasForeignKey(j => j.RuleId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(j => new { j.State, j.CreatedAt });
            e.HasIndex(j => new { j.RuleId, j.State });
        });

        modelBuilder.Entity<JobItem>(e =>
        {
            e.HasOne(i => i.Job).WithMany(j => j.Items).HasForeignKey(i => i.JobId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(i => i.FileEntry).WithMany().HasForeignKey(i => i.FileEntryId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(i => new { i.JobId, i.State });
        });

        modelBuilder.Entity<JobEvent>(e =>
        {
            e.HasOne(x => x.Job).WithMany(j => j.Events).HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.JobId, x.At });
        });

        modelBuilder.Entity<Setting>(e =>
        {
            e.HasKey(s => s.Key);
            e.Property(s => s.Value).IsRequired();
        });
    }
}
