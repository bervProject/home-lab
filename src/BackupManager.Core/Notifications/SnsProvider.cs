using System.Collections.Concurrent;
using Amazon;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using BackupManager.Core.Settings;

namespace BackupManager.Core.Notifications;

/// <summary>Publishes to an SNS topic. Replaceable in tests.</summary>
public interface ISnsPublisher
{
    Task PublishAsync(string topicArn, string subject, string message, CancellationToken ct);
}

/// <summary>Uses the default AWS credential chain (profile or environment, Requirement 13.9). The region comes from the topic ARN.</summary>
public sealed class AwsSnsPublisher : ISnsPublisher
{
    private readonly ConcurrentDictionary<string, IAmazonSimpleNotificationService> _clients = new();

    public async Task PublishAsync(string topicArn, string subject, string message, CancellationToken ct)
    {
        var parts = topicArn.Split(':');
        if (parts.Length < 6 || parts[0] != "arn" || string.IsNullOrEmpty(parts[3]))
            throw new InvalidOperationException("The SNS topic ARN is not valid.");

        var client = _clients.GetOrAdd(parts[3], r => new AmazonSimpleNotificationServiceClient(RegionEndpoint.GetBySystemName(r)));
        await client.PublishAsync(new PublishRequest
        {
            TopicArn = topicArn,
            // SNS subjects: ASCII, at most 100 characters, no line breaks.
            Subject = SanitizeSubject(subject),
            Message = message,
        }, ct).ConfigureAwait(false);
    }

    public static string SanitizeSubject(string subject)
    {
        var ascii = new string(subject.Select(c => c is >= ' ' and <= '~' ? c : ' ').ToArray()).Trim();
        return ascii.Length > 100 ? ascii[..100] : ascii;
    }
}

public sealed class SnsProvider(ISettingsStore settings, ISnsPublisher publisher) : INotificationProvider
{
    public string Name => "SNS";

    public async Task<bool> IsConfiguredAsync(CancellationToken ct) =>
        !string.IsNullOrWhiteSpace(await settings.GetAsync(NotificationSettingKeys.SnsTopicArn, ct).ConfigureAwait(false));

    public async Task SendAsync(AlertMessage alert, CancellationToken ct)
    {
        var topic = await settings.GetAsync(NotificationSettingKeys.SnsTopicArn, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(topic))
            throw new InvalidOperationException("SNS is not configured.");
        await publisher.PublishAsync(topic, alert.Title, alert.Body, ct).ConfigureAwait(false);
    }
}
