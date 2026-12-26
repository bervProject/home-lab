using BackupManager.Core.Logging;
using BackupManager.Core.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupManager.Core.Notifications;

/// <summary>
/// Sends alerts through every configured provider. Provider errors are logged and never thrown to the caller,
/// so a Job's state is never affected by notification problems (Requirement 12.7).
/// </summary>
public sealed class Notifier : INotifier
{
    private readonly IReadOnlyList<INotificationProvider> _providers;
    private readonly ISettingsStore _settings;
    private readonly ISecretRegistry _secrets;
    private readonly TimeProvider _clock;
    private readonly ILogger<Notifier> _logger;
    private readonly AlertThrottle _throttle;

    public Notifier(
        IEnumerable<INotificationProvider> providers,
        ISettingsStore settings,
        ISecretRegistry secrets,
        TimeProvider clock,
        IOptions<NotifierOptions> options,
        ILogger<Notifier> logger)
    {
        _providers = providers.ToList();
        _settings = settings;
        _secrets = secrets;
        _clock = clock;
        _logger = logger;
        _throttle = new AlertThrottle(options.Value.ThrottleInterval);
    }

    public async Task<NotificationResult> SendAsync(AlertMessage alert, CancellationToken ct = default)
    {
        try
        {
            return await SendCoreAsync(alert, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Includes cancellation: the caller is a Job and must not see notification errors.
            _logger.LogError("Notification failed for alert {Kind}: {Error}", alert.Kind, _secrets.Redact(ex.Message));
            return NotificationResult.Of(NotificationStatus.Sent);
        }
    }

    private async Task<NotificationResult> SendCoreAsync(AlertMessage alert, CancellationToken ct)
    {
        if (alert.Kind == AlertKind.JobSucceeded && !await SuccessAlertsEnabledAsync(ct).ConfigureAwait(false))
            return NotificationResult.Of(NotificationStatus.Disabled);

        // Test alerts are explicit user requests and are never throttled (Requirement 12.6).
        var throttled = alert.Kind != AlertKind.Test;
        if (throttled && !_throttle.TryAcquire(alert.ThrottleKey, _clock.GetUtcNow()))
        {
            _logger.LogDebug("Alert {Kind} suppressed by throttle", alert.Kind);
            return NotificationResult.Of(NotificationStatus.Throttled);
        }

        var results = new List<ProviderResult>();
        foreach (var provider in _providers)
        {
            try
            {
                if (!await provider.IsConfiguredAsync(ct).ConfigureAwait(false)) continue;
                await provider.SendAsync(alert, ct).ConfigureAwait(false);
                results.Add(new ProviderResult(provider.Name, ProviderOutcome.Delivered));
            }
            catch (Exception ex)
            {
                var error = _secrets.Redact(ex.Message);
                _logger.LogError("Notification provider {Provider} failed to deliver {Kind} alert: {Error}", provider.Name, alert.Kind, error);
                results.Add(new ProviderResult(provider.Name, ProviderOutcome.Failed, error));
            }
        }

        // Nothing was delivered although providers were configured: do not suppress the next identical alert.
        if (throttled && results.Count > 0 && results.All(r => r.Outcome == ProviderOutcome.Failed))
            _throttle.Release(alert.ThrottleKey);

        return new NotificationResult(NotificationStatus.Sent, results);
    }

    private async Task<bool> SuccessAlertsEnabledAsync(CancellationToken ct)
    {
        var value = await _settings.GetAsync(NotificationSettingKeys.SuccessAlerts, ct).ConfigureAwait(false);
        return bool.TryParse(value, out var enabled) && enabled;
    }
}
