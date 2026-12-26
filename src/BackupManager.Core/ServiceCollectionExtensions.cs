using BackupManager.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BackupManager.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>Binds and validates <see cref="BackupManagerOptions"/> from the "BackupManager" section.</summary>
    public static IServiceCollection AddBackupManagerOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<BackupManagerOptions>()
            .Bind(configuration.GetSection(BackupManagerOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<BackupManagerOptions>, BackupManagerOptionsValidator>();
        return services;
    }
}
