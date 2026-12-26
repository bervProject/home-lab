using BackupManager.Core.Notifications;
using BackupManager.Core.Settings;
using BackupManager.Core.Storage;
using BackupManager.Host.Wiring;

namespace BackupManager.Host.Api;

/// <summary>Settings and the test notification (Requirements 12.6, 13.3, 13.6).</summary>
internal static class SettingsEndpoints
{
    /// <summary>Secrets are never returned: the response only says whether one is stored.</summary>
    public sealed record SettingsDto(
        string? AwsProfile, string? AwsRegion, string? Bucket, long BandwidthLimitBytesPerSecond,
        string? TelegramChatId, bool TelegramBotTokenSet, string? SnsTopicArn, bool SuccessAlerts);

    /// <summary>
    /// Null leaves a value unchanged and an empty string clears it. <see cref="TelegramBotToken"/> is write-only.
    /// </summary>
    public sealed record SettingsUpdate(
        string? AwsProfile = null, string? AwsRegion = null, string? Bucket = null, long? BandwidthLimitBytesPerSecond = null,
        string? TelegramChatId = null, string? TelegramBotToken = null, string? SnsTopicArn = null, bool? SuccessAlerts = null);

    public sealed record ProviderResultDto(string Provider, string Outcome, string? Error);

    public static void MapSettingsEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/settings", async (ISettingsStore settings, S3UploadOptions upload, CancellationToken ct) =>
            Results.Ok(await ReadAsync(settings, upload, ct)));

        api.MapPut("/settings", async (SettingsUpdate? body, ISettingsStore settings, S3UploadOptions upload, CancellationToken ct) =>
        {
            if (body is null) return ApiSupport.BadRequest("Settings are required.");
            if (body.BandwidthLimitBytesPerSecond is < 0) return ApiSupport.BadRequest("The bandwidth limit must not be negative.", "bandwidthLimitBytesPerSecond");
            if (body.Bucket is { Length: > 0 } bucket && !IsValidBucketName(bucket.Trim()))
                return ApiSupport.BadRequest("The bucket name is not valid.", "bucket");
            if (body.SnsTopicArn is { Length: > 0 } arn && !arn.StartsWith("arn:", StringComparison.Ordinal))
                return ApiSupport.BadRequest("The SNS topic must be an ARN.", "snsTopicArn");

            await SetOrClearAsync(settings, AwsSettingKeys.Profile, body.AwsProfile, ct);
            await SetOrClearAsync(settings, AwsSettingKeys.Region, body.AwsRegion, ct);
            await SetOrClearAsync(settings, AwsSettingKeys.Bucket, body.Bucket, ct);
            await SetOrClearAsync(settings, NotificationSettingKeys.TelegramChatId, body.TelegramChatId, ct);
            await SetOrClearAsync(settings, NotificationSettingKeys.SnsTopicArn, body.SnsTopicArn, ct);

            if (body.TelegramBotToken is { } token)
            {
                if (token.Length == 0) await settings.RemoveAsync(NotificationSettingKeys.TelegramBotToken, ct);
                else await settings.SetSecretAsync(NotificationSettingKeys.TelegramBotToken, token.Trim(), ct);
            }
            if (body.SuccessAlerts is { } success)
                await settings.SetAsync(NotificationSettingKeys.SuccessAlerts, success ? "true" : "false", ct);
            if (body.BandwidthLimitBytesPerSecond is { } limit)
            {
                await settings.SetAsync(AwsSettingKeys.BandwidthLimit, limit.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
                upload.BandwidthLimitBytesPerSecond = limit; // takes effect on the next chunk
            }
            return Results.Ok(await ReadAsync(settings, upload, ct));
        });

        // Requirement 12.6: one test message through each configured provider.
        api.MapPost("/notifications/test", async (INotifier notifier, CancellationToken ct) =>
        {
            var result = await notifier.SendAsync(AlertMessage.Test(), ct);
            return Results.Ok(new
            {
                status = result.Status.ToString(),
                providers = result.Providers.Select(p => new ProviderResultDto(p.Provider, p.Outcome.ToString(), p.Error)).ToList(),
            });
        });
    }

    private static async Task<SettingsDto> ReadAsync(ISettingsStore settings, S3UploadOptions upload, CancellationToken ct)
    {
        var success = await settings.GetAsync(NotificationSettingKeys.SuccessAlerts, ct);
        string? chat = await settings.GetAsync(NotificationSettingKeys.TelegramChatId, ct);
        return new SettingsDto(
            await settings.GetAsync(AwsSettingKeys.Profile, ct),
            await settings.GetAsync(AwsSettingKeys.Region, ct),
            await settings.GetAsync(AwsSettingKeys.Bucket, ct),
            upload.BandwidthLimitBytesPerSecond,
            chat,
            await settings.GetSecretAsync(NotificationSettingKeys.TelegramBotToken, ct) is not null,
            await settings.GetAsync(NotificationSettingKeys.SnsTopicArn, ct),
            string.Equals(success, "true", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task SetOrClearAsync(ISettingsStore settings, string key, string? value, CancellationToken ct)
    {
        if (value is null) return;
        var trimmed = value.Trim();
        if (trimmed.Length == 0) await settings.RemoveAsync(key, ct);
        else await settings.SetAsync(key, trimmed, ct);
    }

    /// <summary>S3 bucket naming rules: 3 to 63 characters, lowercase letters, digits, dots, and hyphens, starting and ending with a letter or digit.</summary>
    private static bool IsValidBucketName(string name)
        => name.Length is >= 3 and <= 63
           && (char.IsAsciiLetterLower(name[0]) || char.IsAsciiDigit(name[0]))
           && (char.IsAsciiLetterLower(name[^1]) || char.IsAsciiDigit(name[^1]))
           && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-');
}
