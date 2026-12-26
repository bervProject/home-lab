using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BackupManager.Core.Settings;

public static class SettingsServiceCollectionExtensions
{
    public const string ApplicationName = "BackupManager";

    /// <summary>Default per-machine key directory: %ProgramData%\BackupManager\keys or ~/.local/share/BackupManager/keys.</summary>
    public static string DefaultKeyDirectory() =>
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BackupManager", "keys")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BackupManager", "keys");

    /// <summary>Registers the EF Core <see cref="ISettingRepository"/>. Requires <c>AddBackupManagerDatabase</c>.</summary>
    public static IServiceCollection AddEfSettingRepository(this IServiceCollection services)
    {
        services.AddSingleton<ISettingRepository, EfSettingRepository>();
        return services;
    }

    /// <summary>
    /// Registers Data Protection with the key ring in <paramref name="keyDirectory"/>.
    /// Windows: keys are encrypted with DPAPI. Linux: key files are restricted to mode 0600.
    /// Also registers <see cref="ISettingsStore"/>; an <see cref="ISettingRepository"/> must be registered separately.
    /// </summary>
    public static IServiceCollection AddBackupManagerSettings(this IServiceCollection services, string? keyDirectory = null)
    {
        var dir = new DirectoryInfo(keyDirectory ?? DefaultKeyDirectory());

        var builder = services.AddDataProtection().SetApplicationName(ApplicationName);

        if (OperatingSystem.IsWindows())
        {
            builder.PersistKeysToFileSystem(dir);
            builder.ProtectKeysWithDpapi();
        }
        else
        {
            var repository = new RestrictedFileXmlRepository(dir);
            services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(
                new ConfigureOptions<KeyManagementOptions>(o => o.XmlRepository = repository));
        }

        services.AddSingleton<ISettingsStore, SettingsStore>();
        return services;
    }
}
