using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;

namespace BackupManager.Host;

/// <summary>
/// Serves the built Dashboard (Vite output) as static files with an SPA fallback to index.html.
/// The files come from <c>BackupManager:DashboardDirectory</c> when set, otherwise from the host web root
/// (<c>wwwroot</c>). Static files are served before authentication so the login page can load; every
/// /api and /hubs request still goes through the normal authentication pipeline.
/// </summary>
public static class SpaHostingExtensions
{
    public const string DashboardDirectoryKey = "BackupManager:DashboardDirectory";
    private const string IndexFile = "index.html";

    /// <summary>
    /// Adds the static file middleware. Call before UseBackupManagerAuthentication so assets are public.
    /// API and hub paths are never served from disk.
    /// </summary>
    public static IApplicationBuilder UseSpaHosting(this WebApplication app)
    {
        var files = ResolveFileProvider(app);
        if (files is null)
        {
            app.Logger.LogWarning("Dashboard files not found; the web UI will not be served. Set {Key} or publish the dashboard into wwwroot.", DashboardDirectoryKey);
            return app;
        }

        app.UseWhen(ctx => !IsBackendPath(ctx.Request.Path), branch =>
            branch.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = files,
                OnPrepareResponse = ctx => SetCaching(ctx.Context, ctx.File.Name),
            }));
        return app;
    }

    /// <summary>
    /// Maps the fallback that returns index.html for client-side routes. Anonymous so the login page loads.
    /// Unknown /api and /hubs paths keep returning 404 instead of HTML.
    /// </summary>
    public static IEndpointRouteBuilder MapSpaFallback(this WebApplication app)
    {
        var files = ResolveFileProvider(app);
        var index = files?.GetFileInfo(IndexFile);
        if (index is null || !index.Exists)
            return app;

        app.MapFallback(async ctx =>
        {
            if (IsBackendPath(ctx.Request.Path) || !(HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            ctx.Response.ContentType = "text/html; charset=utf-8";
            SetCaching(ctx, IndexFile);
            if (HttpMethods.IsHead(ctx.Request.Method))
                return;
            await using var stream = index.CreateReadStream();
            await stream.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
        }).AllowAnonymous();
        return app;
    }

    internal static bool IsBackendPath(PathString path) =>
        path.StartsWithSegments("/api") || path.StartsWithSegments("/hubs");

    private static void SetCaching(HttpContext ctx, string fileName)
    {
        // Hashed assets are immutable; index.html must be revalidated so new builds are picked up.
        ctx.Response.Headers[HeaderNames.CacheControl] = string.Equals(fileName, IndexFile, StringComparison.OrdinalIgnoreCase)
            ? "no-cache"
            : "public, max-age=31536000, immutable";
    }

    private static IFileProvider? ResolveFileProvider(WebApplication app)
    {
        var configured = app.Configuration[DashboardDirectoryKey];
        IFileProvider provider;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var full = Path.GetFullPath(configured, app.Environment.ContentRootPath);
            if (!Directory.Exists(full))
                return null;
            provider = new PhysicalFileProvider(full);
        }
        else
        {
            provider = app.Environment.WebRootFileProvider;
        }
        return provider.GetFileInfo(IndexFile).Exists ? provider : null;
    }
}
