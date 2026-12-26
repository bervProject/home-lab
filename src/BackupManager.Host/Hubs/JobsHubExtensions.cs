using BackupManager.Core.Jobs;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackupManager.Host.Hubs;

public static class JobsHubExtensions
{
    public const string HubPath = "/hubs/jobs";

    /// <summary>
    /// Registers SignalR, the snapshot service, and the background services that feed the hub.
    /// Needs <c>IJobEventPublisher</c>, <c>IVolumeProvider</c>, and the database factory from other registrations.
    /// </summary>
    public static IServiceCollection AddJobsHub(this IServiceCollection services)
    {
        services.AddJobEventPublisher(); // TryAdd, so a central registration wins
        services.AddSignalR()
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
        services.TryAddSingleton<VolumeStateCache>();
        services.TryAddSingleton<JobsSnapshotService>();
        services.AddHostedService<JobsHubBroadcaster>();
        services.AddHostedService<VolumeChangePoller>();
        return services;
    }

    /// <summary>Maps <c>/hubs/jobs</c>. Authentication is required.</summary>
    public static IEndpointRouteBuilder MapJobsHub(this IEndpointRouteBuilder routes)
    {
        routes.MapHub<JobsHub>(HubPath).RequireAuthorization();
        return routes;
    }
}
