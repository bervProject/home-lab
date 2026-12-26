using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackupManager.Core.Notifications;

public static class NotificationServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <see cref="INotifier"/> with the Telegram and SNS providers.
    /// Requires <c>ISettingsStore</c> and <c>ISecretRegistry</c>.
    /// </summary>
    public static IServiceCollection AddBackupManagerNotifications(this IServiceCollection services)
    {
        services.AddOptions<NotifierOptions>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ISnsPublisher, AwsSnsPublisher>();
        services.AddSingleton<INotificationProvider>(sp => new TelegramProvider(
            sp.GetRequiredService<Settings.ISettingsStore>(),
            sp.GetRequiredService<Logging.ISecretRegistry>(),
            new HttpClient { Timeout = TimeSpan.FromSeconds(30) }));
        services.AddSingleton<INotificationProvider, SnsProvider>();
        services.AddSingleton<INotifier, Notifier>();
        return services;
    }
}
