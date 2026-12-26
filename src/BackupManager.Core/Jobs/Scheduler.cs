using BackupManager.Core.Data;
using BackupManager.Core.Rules;
using Cronos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackupManager.Core.Jobs;

/// <summary>Manual run entry point (Requirement 10.2). The API endpoint <c>POST /api/rules/{id}/run</c> calls this.</summary>
public interface IBackupScheduler
{
    Task<BackupEnqueueResult> RunNowAsync(long ruleId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Enqueues backup Jobs when a rule's cron time is reached (Requirement 10.1), on manual request (10.2), and once at
/// startup for a missed run when the rule enables catch-up (10.4). Cron is evaluated in the host time zone.
/// Rules are re-read on every tick, so a deleted rule stops firing (Requirement 4.5), and the enqueue gate also
/// refuses rules that no longer exist.
/// </summary>
public sealed class Scheduler(
    IBackupRuleService rules,
    IBackupJobEnqueuer enqueuer,
    IDbContextFactory<BackupDbContext> factory,
    TimeProvider clock,
    ILogger<Scheduler> logger,
    TimeZoneInfo? timeZone = null) : BackgroundService, IBackupScheduler
{
    /// <summary>Upper bound for one sleep, so rule edits and deletes take effect promptly.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    private readonly TimeZoneInfo _zone = timeZone ?? TimeZoneInfo.Local;
    private readonly Dictionary<long, (string Cron, DateTime DueUtc)> _due = [];

    public Task<BackupEnqueueResult> RunNowAsync(long ruleId, CancellationToken cancellationToken = default)
        => enqueuer.TryEnqueueAsync(ruleId, JobTrigger.Manual, cancellationToken);

    /// <summary>
    /// For each rule with catch-up and a cron, enqueues one Job if a scheduled time passed after the rule's most recent
    /// backup Job was created. Rules with no backup history have no baseline and are skipped.
    /// </summary>
    public async Task CatchUpAsync(CancellationToken cancellationToken = default)
    {
        var now = Now;
        foreach (var rule in await rules.ListAsync(cancellationToken))
        {
            if (!rule.CatchUp || !CronValidator.TryParse(rule.Cron, out var cron)) continue;

            DateTime? last;
            await using (var db = await factory.CreateDbContextAsync(cancellationToken))
            {
                last = await db.Jobs.Where(j => j.RuleId == rule.Id && j.Type == JobType.Backup)
                    .OrderByDescending(j => j.CreatedAt).Select(j => (DateTime?)j.CreatedAt).FirstOrDefaultAsync(cancellationToken);
            }
            if (last is null) continue;

            var missed = cron!.GetNextOccurrence(DateTime.SpecifyKind(last.Value, DateTimeKind.Utc), _zone);
            if (missed is null || missed.Value > now) continue;
            await EnqueueAsync(rule, JobTrigger.CatchUp, cancellationToken);
        }
    }

    /// <summary>Fires every rule whose due time has been reached, then returns the delay until the next due time.</summary>
    public async Task<TimeSpan> TickAsync(CancellationToken cancellationToken = default)
    {
        var now = Now;
        var list = await rules.ListAsync(cancellationToken);
        var seen = new HashSet<long>();
        var next = now + RefreshInterval;

        foreach (var rule in list)
        {
            if (!CronValidator.TryParse(rule.Cron, out var cron)) continue;
            seen.Add(rule.Id);

            if (!_due.TryGetValue(rule.Id, out var entry) || entry.Cron != rule.Cron)
            {
                if (cron!.GetNextOccurrence(now, _zone) is not { } first) { _due.Remove(rule.Id); continue; }
                entry = (rule.Cron!, first);
            }
            if (entry.DueUtc <= now)
            {
                await EnqueueAsync(rule, JobTrigger.Schedule, cancellationToken);
                if (cron!.GetNextOccurrence(now, _zone) is not { } following) { _due.Remove(rule.Id); continue; }
                entry = (rule.Cron!, following);
            }
            _due[rule.Id] = entry;
            if (entry.DueUtc < next) next = entry.DueUtc;
        }

        foreach (var id in _due.Keys.Where(id => !seen.Contains(id)).ToList()) _due.Remove(id);
        var delay = next - Now;
        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await CatchUpAsync(stoppingToken); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Catch-up scan failed"); }

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = RefreshInterval;
            try { delay = await TickAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Scheduler tick failed"); }

            try { await Task.Delay(delay < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : delay, clock, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task EnqueueAsync(BackupRule rule, JobTrigger trigger, CancellationToken ct)
    {
        try
        {
            var result = await enqueuer.TryEnqueueAsync(rule.Id, trigger, ct);
            logger.LogInformation("Rule {RuleId} {Trigger} trigger: {Status}", rule.Id, trigger, result.Status);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to enqueue backup Job for rule {RuleId}", rule.Id);
        }
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
}

public static class SchedulerServiceCollectionExtensions
{
    /// <summary>Registers the Scheduler. Requires the job engine, <see cref="IBackupRuleService"/>, and the database.</summary>
    public static IServiceCollection AddScheduler(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddBackupJobEnqueuer();
        services.TryAddSingleton<Scheduler>(sp => new Scheduler(
            sp.GetRequiredService<IBackupRuleService>(),
            sp.GetRequiredService<IBackupJobEnqueuer>(),
            sp.GetRequiredService<IDbContextFactory<BackupDbContext>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<Scheduler>>()));
        services.TryAddSingleton<IBackupScheduler>(sp => sp.GetRequiredService<Scheduler>());
        services.AddHostedService(sp => sp.GetRequiredService<Scheduler>());
        return services;
    }
}
