using BackupManager.Core.Logging;
using BackupManager.Core.Notifications;
using BackupManager.Core.Settings;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public sealed class AlertThrottlingPropertyTests : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    private readonly string _keyDir = Path.Combine(Path.GetTempPath(), "bm-keys-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _sp;
    private readonly ISettingsStore _settings;

    public AlertThrottlingPropertyTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISettingRepository>(new InMemorySettingRepository());
        services.AddBackupManagerSettings(_keyDir);
        _sp = services.BuildServiceProvider();
        _settings = _sp.GetRequiredService<ISettingsStore>();
    }

    public void Dispose()
    {
        _sp.Dispose();
        if (Directory.Exists(_keyDir)) Directory.Delete(_keyDir, true);
    }

    private sealed class RecordingProvider : INotificationProvider
    {
        public List<AlertMessage> Sent { get; } = [];
        public string Name => "Recorder";
        public Task<bool> IsConfiguredAsync(CancellationToken ct) => Task.FromResult(true);
        public Task SendAsync(AlertMessage alert, CancellationToken ct)
        {
            Sent.Add(alert);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Feature: local-disk-backup-manager, Property 24: Alert throttling.
    /// For any sequence of timestamped alerts, identical alerts within the throttle interval produce one delivery,
    /// and identical alerts spaced at or beyond the interval each produce a delivery.
    /// **Validates: Requirements 12.8**
    /// </summary>
    [Property(MaxTest = 200)]
    public bool Identical_Alerts_Are_Throttled_Per_Interval(PositiveInt[] gapsSeconds, byte[] keys)
    {
        var count = Math.Min(gapsSeconds.Length, keys.Length);
        var clock = new FakeTimeProvider();
        var provider = new RecordingProvider();
        var notifier = new Notifier(
            [provider], _settings, new SecretRegistry(), clock,
            Options.Create(new NotifierOptions { ThrottleInterval = Interval }),
            NullLogger<Notifier>.Instance);

        var lastDelivered = new Dictionary<int, DateTimeOffset>();
        var expectedDeliveries = new List<int>();
        var ok = true;

        for (var i = 0; i < count; i++)
        {
            // Gaps cluster around the interval so both sides of the boundary (including exactly equal) are exercised.
            var gap = TimeSpan.FromSeconds(gapsSeconds[i].Get % 1300);
            clock.Advance(gap);
            var now = clock.GetUtcNow();
            var key = keys[i] % 3;

            var shouldDeliver = !lastDelivered.TryGetValue(key, out var last) || now - last >= Interval;
            if (shouldDeliver)
            {
                lastDelivered[key] = now;
                expectedDeliveries.Add(key);
            }

            var before = provider.Sent.Count;
            var result = notifier.SendAsync(AlertMessage.JobFailed("Rule" + key, "error")).GetAwaiter().GetResult();
            var delivered = provider.Sent.Count - before;

            ok &= delivered == (shouldDeliver ? 1 : 0);
            ok &= result.Status == (shouldDeliver ? NotificationStatus.Sent : NotificationStatus.Throttled);
        }

        ok &= provider.Sent.Count == expectedDeliveries.Count;
        return ok;
    }
}
