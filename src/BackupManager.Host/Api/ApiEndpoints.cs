namespace BackupManager.Host.Api;

public static class ApiEndpoints
{
    /// <summary>
    /// Maps the REST API under /api. Every endpoint requires a signed-in user, and unsafe methods also need the
    /// anti-forgery header (see UseBackupManagerAuthentication). Auth endpoints are mapped separately by MapAuthEndpoints.
    /// </summary>
    public static IEndpointRouteBuilder MapBackupManagerApi(this IEndpointRouteBuilder routes)
    {
        var api = routes.MapGroup("/api").RequireAuthorization();

        // Known Core and AWS failures become 4xx/502 responses instead of a generic 500.
        api.AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ApiSupport.MapException(ex) is not null)
            {
                return ApiSupport.MapException(ex);
            }
        });

        api.MapVolumeEndpoints();
        api.MapRuleEndpoints();
        api.MapJobEndpoints();
        api.MapStorageEndpoints();
        api.MapSettingsEndpoints();
        return routes;
    }
}
