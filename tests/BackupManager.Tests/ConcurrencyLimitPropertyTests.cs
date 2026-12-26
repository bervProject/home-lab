using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Tests;

public sealed class ConcurrencyLimitPropertyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-conc-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _sp;

    public ConcurrencyLimitPropertyTests()
    {
        _sp = new ServiceCollection()
            .AddBackupManagerDatabase(Path.Combine(_dir, "test.db"))
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IJobQueue, JobQueue>()
            .BuildServiceProvider();
        _sp.MigrateBackupManagerDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _sp.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>
    /// Feature: local-disk-backup-manager, Property 21: Concurrency limit.
    /// For any set of queued Jobs and limit n, interleaving claims and completions never yields more than n Running Jobs,
    /// and a claim fails only when n Jobs are Running or nothing is queued.
    /// **Validates: Requirements 9.10**
    /// </summary>
    [Property(MaxTest = 100)]
    public bool Running_jobs_never_exceed_the_concurrency_limit(byte rawJobs, byte rawLimit, bool[] rawOps)
    {
        var jobCount = rawJobs % 13;
        var limit = rawLimit % 6 + 1;
        // true = try to claim, false = finish one running Job. Always ends with enough claims to drain the queue.
        var ops = (rawOps ?? []).Take(40).Concat(Enumerable.Repeat(true, jobCount + 1)).ToList();
        return RunAsync(jobCount, limit, ops).GetAwaiter().GetResult();
    }

    private async Task<bool> RunAsync(int jobCount, int limit, List<bool> ops)
    {
        var queue = _sp.GetRequiredService<IJobQueue>();
        var factory = _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>();
        await using (var reset = await factory.CreateDbContextAsync())
            await reset.Jobs.ExecuteDeleteAsync();

        for (var i = 0; i < jobCount; i++) await queue.EnqueueAsync(JobType.Backup, null, JobTrigger.Manual);

        var running = new List<long>();
        var queued = jobCount;
        foreach (var claim in ops)
        {
            if (claim)
            {
                var job = await queue.ClaimNextAsync(limit);
                var shouldClaim = queued > 0 && running.Count < limit;
                if ((job is not null) != shouldClaim) return false;
                if (job is not null) { running.Add(job.Id); queued--; }
            }
            else if (running.Count > 0)
            {
                if (!await queue.TransitionAsync(running[0], JobOperation.Succeed)) return false;
                running.RemoveAt(0);
            }

            await using var db = await factory.CreateDbContextAsync();
            var actual = await db.Jobs.CountAsync(j => j.State == JobState.Running);
            if (actual > limit || actual != running.Count) return false;
        }
        return true;
    }
}
