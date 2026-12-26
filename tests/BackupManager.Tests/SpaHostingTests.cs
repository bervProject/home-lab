using System.Net;
using BackupManager.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Tests;

/// <summary>SPA static hosting: public assets, index.html fallback, API/hub paths untouched (Requirements 14.1, 14.2).</summary>
public sealed class SpaHostingTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-spa-" + Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "assets"));
        await File.WriteAllTextAsync(Path.Combine(_dir, "index.html"), "<html>spa</html>");
        await File.WriteAllTextAsync(Path.Combine(_dir, "assets", "app.js"), "console.log(1)");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration[SpaHostingExtensions.DashboardDirectoryKey] = _dir;
        // Same shape as production: everything requires auth unless marked anonymous.
        builder.Services.AddAuthentication("t").AddCookie("t");
        builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(
            new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

        _app = builder.Build();
        _app.UseSpaHosting();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapGet("/api/ping", () => "pong");
        _app.MapSpaFallback();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        Directory.Delete(_dir, true);
    }

    [Fact]
    public async Task Index_and_assets_are_served_without_authentication()
    {
        var index = await _client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.Contains("spa", await index.Content.ReadAsStringAsync());

        var asset = await _client.GetAsync("/assets/app.js");
        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
    }

    [Fact]
    public async Task Client_routes_fall_back_to_index_html()
    {
        var response = await _client.GetAsync("/jobs/42");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("spa", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/api/missing")]
    [InlineData("/hubs/missing")]
    public async Task Unknown_api_and_hub_paths_are_not_answered_with_index_html(string path)
    {
        var response = await _client.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("spa", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Existing_api_endpoints_still_require_authentication()
    {
        var response = await _client.GetAsync("/api/ping");
        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
    }
}
