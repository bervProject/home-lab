using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Tests;

public sealed class OneActiveJobPerRulePropertyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-oneactive-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _sp;

    public OneActiveJobPerRulePropertyTests()
    {
        _sp = new ServiceCollection()
            .AddBackupManagerDatabase(Path.Combine(_dir, "test.db"))
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IJobQueue, JobQueue>()
            .AddBackupJobEnqueuer()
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
    /// Feature: local-disk-backup-manager, Property 23: One active backup Job per rule.
    /// For any sequence of triggers, claims, and completions for one rule, at most one backup Job is Queued or Running
    /// after every step, and a trigger is accepted exactly when no Job was active.
    /// **Validates: Requirements 10.5**
    /// </summary>
    [Property(MaxTest = 100)]
    public bool At_most_one_backup_job_is_queued_or_running(byte[] rawOps)
    {
        var ops = (rawOps ?? []).Take(40).Select(b => b % 7).ToList();
        return RunAsync(ops).GetAwaiter().GetResult();
    }

    private async Task<bool> RunAsync(List<int> ops)
    {
        var enqueuer = _sp.GetRequiredService<IBackupJobEnqueuer>();
        var queue = _sp.GetRequiredService<IJobQueue>();
        var factory = _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>();

        long ruleId;
        await using (var setup = await factory.CreateDbContextAsync())
        {
            await setup.Jobs.ExecuteDeleteAsync();
            await setup.BackupRules.ExecuteDeleteAsync();
            var rule = new BackupRule { Name = "r", DestPrefix = "p" };
            setup.BackupRules.Add(rule);
            await setup.SaveChangesAsync();
            ruleId = rule.Id;
        }

        foreach (var op in ops)
        {
            var wasActive = await ActiveJobsAsync(factory, ruleId);
            switch (op)
            {
                case 0:
                case 1:
                case 2: // trigger from schedule, manual, or watcher
                    var trigger = (JobTrigger)Enum.GetValues<JobTrigger>().GetValue(op % Enum.GetValues<JobTrigger>().Length)!;
                    var result = await enqueuer.TryEnqueueAsync(ruleId, trigger);
                    if (result.Enqueued == (wasActive.Count > 0)) return false;
                    break;
                case 3: // worker claims
                    await queue.ClaimNextAsync(1);
                    break;
                case 4: // running Job succeeds
                    await FinishRunningAsync(queue, wasActive, JobOperation.Succeed);
                    break;
                case 5: // running Job fails
                    await FinishRunningAsync(queue, wasActive, JobOperation.Fail);
                    break;
                case 6: // running Job cancelled
                    await FinishRunningAsync(queue, wasActive, JobOperation.Cancel);
                    break;
            }

            if ((await ActiveJobsAsync(factory, ruleId)).Count > 1) return false;
        }
        return true;
    }

    private static async Task FinishRunningAsync(IJobQueue queue, List<Job> active, JobOperation operation)
    {
        var running = active.FirstOrDefault(j => j.State == JobState.Running);
        if (running is not null) await queue.TransitionAsync(running.Id, operation);
    }

    private static async Task<List<Job>> ActiveJobsAsync(IDbContextFactory<BackupDbContext> factory, long ruleId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Jobs.AsNoTracking()
            .Where(j => j.RuleId == ruleId && j.Type == JobType.Backup
                && (j.State == JobState.Queued || j.State == JobState.Running))
            .ToListAsync();
    }
}
