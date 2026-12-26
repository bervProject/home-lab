using System.Net.Http.Json;
using BackupManager.Core.Logging;
using BackupManager.Core.Settings;

namespace BackupManager.Core.Notifications;

/// <summary>Sends alerts with the Telegram Bot API. The bot token is a secret and is registered for log redaction (Requirement 13.7).</summary>
public sealed class TelegramProvider(ISettingsStore settings, ISecretRegistry secrets, HttpClient http) : INotificationProvider
{
    public const string DefaultApiBase = "https://api.telegram.org";

    public string Name => "Telegram";

    public async Task<bool> IsConfiguredAsync(CancellationToken ct)
    {
        var (token, chatId) = await LoadAsync(ct).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(chatId);
    }

    public async Task SendAsync(AlertMessage alert, CancellationToken ct)
    {
        var (token, chatId) = await LoadAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(chatId))
            throw new InvalidOperationException("Telegram is not configured.");

        var baseAddress = http.BaseAddress?.ToString().TrimEnd('/') ?? DefaultApiBase;
        var url = $"{baseAddress}/bot{token}/sendMessage";
        using var response = await http.PostAsJsonAsync(url, new { chat_id = chatId, text = $"{alert.Title}\n{alert.Body}" }, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Telegram returned HTTP {(int)response.StatusCode}.");
    }

    private async Task<(string? Token, string? ChatId)> LoadAsync(CancellationToken ct)
    {
        var token = await settings.GetSecretAsync(NotificationSettingKeys.TelegramBotToken, ct).ConfigureAwait(false);
        // Register before the token is used anywhere, so it is masked even in HTTP exception messages.
        secrets.Register(token);
        var chatId = await settings.GetAsync(NotificationSettingKeys.TelegramChatId, ct).ConfigureAwait(false);
        return (token, chatId);
    }
}
