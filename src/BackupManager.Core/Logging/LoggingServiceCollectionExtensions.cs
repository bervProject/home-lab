using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackupManager.Core.Logging;

public static class LoggingServiceCollectionExtensions
{
    /// <summary>Registers the shared <see cref="ISecretRegistry"/> singleton.</summary>
    public static IServiceCollection AddSecretRegistry(this IServiceCollection services)
    {
        services.TryAddSingleton<ISecretRegistry, SecretRegistry>();
        return services;
    }
}
