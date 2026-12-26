using System.Net;
using System.Net.Http.Json;
using BackupManager.Core.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace BackupManager.Tests;

[Collection("Host")]
public sealed class AuthenticationTests : IDisposable
{
    private const string Password = "correct horse battery";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-auth-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;

    public AuthenticationTests()
    {
        // Program reads these while building, before WebApplicationFactory overrides apply, so use env vars.
        Environment.SetEnvironmentVariable("BackupManager__DatabasePath", Path.Combine(_dir, "t.db"));
        Environment.SetEnvironmentVariable("BackupManager__KeyDirectory", Path.Combine(_dir, "keys"));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseEnvironment("Testing"));
    }

    public void Dispose()
    {
        _factory.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private HttpClient NewClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

    private sealed record Status(bool SetupRequired, bool Authenticated, string CsrfToken);

    private static async Task<string> TokenAsync(HttpClient c) =>
        (await c.GetFromJsonAsync<Status>("/api/auth/status"))!.CsrfToken;

    private static async Task<HttpResponseMessage> PostAsync(HttpClient c, string url, object? body, string? token)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body ?? new { }) };
        if (token is not null) req.Headers.Add("X-CSRF-TOKEN", token);
        return await c.SendAsync(req);
    }

    private async Task<HttpClient> SetupAsync()
    {
        var c = NewClient();
        var r = await PostAsync(c, "/api/auth/setup", new { Password }, await TokenAsync(c));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return c;
    }

    [Fact]
    public async Task Protected_endpoint_requires_authentication_but_status_and_health_do_not()
    {
        var c = NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/anything")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(c, "/api/auth/logout", null, await TokenAsync(c))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/auth/status")).StatusCode);
    }

    [Fact]
    public async Task Setup_signs_in_and_cannot_be_repeated()
    {
        var c = await SetupAsync();
        Assert.True((await c.GetFromJsonAsync<Status>("/api/auth/status"))!.Authenticated);
        var again = await PostAsync(c, "/api/auth/setup", new { Password = "another long password" }, await TokenAsync(c));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Short_password_is_rejected_at_setup()
    {
        var c = NewClient();
        var r = await PostAsync(c, "/api/auth/setup", new { Password = "short" }, await TokenAsync(c));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Post_without_antiforgery_token_is_rejected()
    {
        var c = NewClient();
        await TokenAsync(c);
        var r = await PostAsync(c, "/api/auth/setup", new { Password }, null);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Login_succeeds_after_logout_and_logout_ends_the_session()
    {
        var c = await SetupAsync();
        var token = await TokenAsync(c);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(c, "/api/auth/logout", null, token)).StatusCode);
        Assert.False((await c.GetFromJsonAsync<Status>("/api/auth/status"))!.Authenticated);

        var login = await PostAsync(c, "/api/auth/login", new { Password }, await TokenAsync(c));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.True((await c.GetFromJsonAsync<Status>("/api/auth/status"))!.Authenticated);
    }

    [Fact]
    public async Task Five_failed_logins_lock_out_even_the_correct_password()
    {
        var setup = await SetupAsync();
        var c = NewClient();
        for (var i = 0; i < 4; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(c, "/api/auth/login", new { Password = "wrong password!" }, await TokenAsync(c))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(c, "/api/auth/login", new { Password = "wrong password!" }, await TokenAsync(c))).StatusCode);

        var r = await PostAsync(c, "/api/auth/login", new { Password }, await TokenAsync(c));
        Assert.Equal(HttpStatusCode.TooManyRequests, r.StatusCode);
        Assert.True(r.Headers.RetryAfter is not null);
    }

    [Fact]
    public void Password_hash_is_salted_and_verifies()
    {
        var a = PasswordHasher.Hash("pw", 1000);
        var b = PasswordHasher.Hash("pw", 1000);
        Assert.NotEqual(a, b);
        Assert.True(PasswordHasher.Verify("pw", a));
        Assert.False(PasswordHasher.Verify("other", a));
        Assert.False(PasswordHasher.Verify("pw", "garbage"));
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public void Lockout_expires_after_the_interval()
    {
        var time = new ManualTime();
        var t = new LoginThrottle(time);
        for (var i = 0; i < 5; i++) t.RecordFailure();
        Assert.True(t.IsLockedOut(out _));
        time.Advance(LoginThrottle.DefaultLockout + TimeSpan.FromSeconds(1));
        Assert.False(t.IsLockedOut(out _));
    }
}
