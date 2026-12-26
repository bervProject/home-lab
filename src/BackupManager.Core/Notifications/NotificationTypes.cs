namespace BackupManager.Core.Notifications;

public enum AlertKind
{
    JobFailed,
    SafetyStop,
    JobSucceeded,
    Test,
}

/// <summary>An alert. Two alerts with equal <see cref="ThrottleKey"/> are "identical" for throttling (Requirement 12.8).</summary>
public sealed record AlertMessage(AlertKind Kind, string Title, string Body, string? RuleName = null)
{
    public string ThrottleKey => $"{Kind}\u001f{RuleName}\u001f{Title}\u001f{Body}";

    /// <summary>Requirement 12.3: names the Backup_Rule and the error.</summary>
    public static AlertMessage JobFailed(string ruleName, string error) =>
        new(AlertKind.JobFailed, $"Backup failed: {ruleName}", $"Backup rule \"{ruleName}\" failed. Error: {error}", ruleName);

    /// <summary>Requirement 12.4: names the Backup_Rule and the safety condition.</summary>
    public static AlertMessage SafetyStop(string ruleName, string condition) =>
        new(AlertKind.SafetyStop, $"Safety stop: {ruleName}", $"Backup rule \"{ruleName}\" stopped before any delete. Condition: {condition}", ruleName);

    /// <summary>Requirement 12.5: summary of a successful run.</summary>
    public static AlertMessage JobSucceeded(string ruleName, string summary) =>
        new(AlertKind.JobSucceeded, $"Backup succeeded: {ruleName}", $"Backup rule \"{ruleName}\" succeeded. {summary}", ruleName);

    /// <summary>Requirement 12.6.</summary>
    public static AlertMessage Test() =>
        new(AlertKind.Test, "Test notification", "This is a test message from Local Disk Backup Manager.");
}

/// <summary>A delivery channel such as Telegram or SNS.</summary>
public interface INotificationProvider
{
    string Name { get; }

    /// <summary>True when the provider has all the settings it needs.</summary>
    Task<bool> IsConfiguredAsync(CancellationToken ct);

    /// <summary>Delivers the alert. Throws on failure; <see cref="Notifier"/> catches and logs.</summary>
    Task SendAsync(AlertMessage alert, CancellationToken ct);
}

public enum ProviderOutcome
{
    Delivered,
    Failed,
}

public sealed record ProviderResult(string Provider, ProviderOutcome Outcome, string? Error = null);

public enum NotificationStatus
{
    /// <summary>Handed to every configured provider (or there were none).</summary>
    Sent,
    /// <summary>Identical alert already sent within the throttle interval.</summary>
    Throttled,
    /// <summary>Success alerts are disabled.</summary>
    Disabled,
}

public sealed record NotificationResult(NotificationStatus Status, IReadOnlyList<ProviderResult> Providers)
{
    public static NotificationResult Of(NotificationStatus status) => new(status, []);
}

public interface INotifier
{
    /// <summary>Sends the alert through all configured providers. Never throws (Requirement 12.7).</summary>
    Task<NotificationResult> SendAsync(AlertMessage alert, CancellationToken ct = default);
}

public sealed class NotifierOptions
{
    /// <summary>Identical alerts within this interval are sent once (Requirement 12.8).</summary>
    public TimeSpan ThrottleInterval { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>Setting keys used by the notification providers.</summary>
public static class NotificationSettingKeys
{
    public const string TelegramBotToken = "notifications:telegram:botToken";
    public const string TelegramChatId = "notifications:telegram:chatId";
    public const string SnsTopicArn = "notifications:sns:topicArn";
    public const string SuccessAlerts = "notifications:successAlerts";
}
