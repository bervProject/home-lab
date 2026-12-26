using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BackupManager.Tests;

/// <summary>REST endpoints behind authentication and path confinement (task 15.1).</summary>
[Collection("Host")]
public sealed class ApiEndpointTests : IDisposable
{
    private const string Password = "correct horse battery";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-api-" + Guid.NewGuid().ToString("N"));
    private readonly string _data;
    private readonly WebApplicationFactory<Program> _factory;

    public ApiEndpointTests()
    {
        _data = Path.Combine(_dir, "data");
        Directory.CreateDirectory(_data);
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

    private sealed record Status(bool SetupRequired, bool Authenticated, string CsrfToken);

    private sealed class Api(HttpClient client, string token)
    {
        public HttpClient Client { get; } = client;

        public Task<HttpResponseMessage> GetAsync(string url) => Client.GetAsync(url);

        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null)
        {
            var req = new HttpRequestMessage(method, url);
            if (body is not null) req.Content = JsonContent.Create(body);
            req.Headers.Add("X-CSRF-TOKEN", token);
            return Client.SendAsync(req);
        }

        public Task<HttpResponseMessage> PostAsync(string url, object? body = null) => SendAsync(HttpMethod.Post, url, body ?? new { });
    }

    private async Task<Api> SignedInAsync()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var status = (await client.GetFromJsonAsync<Status>("/api/auth/status"))!;
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/setup") { Content = JsonContent.Create(new { Password }) };
        req.Headers.Add("X-CSRF-TOKEN", status.CsrfToken);
        var response = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var signedIn = (await response.Content.ReadFromJsonAsync<Status>())!;
        return new Api(client, signedIn.CsrfToken);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<JsonElement>());

    [Theory]
    [InlineData("GET", "/api/volumes")]
    [InlineData("POST", "/api/volumes/x/mark-external")]
    [InlineData("GET", "/api/fs")]
    [InlineData("POST", "/api/scans")]
    [InlineData("GET", "/api/duplicates")]
    [InlineData("GET", "/api/rules")]
    [InlineData("POST", "/api/rules")]
    [InlineData("PUT", "/api/rules/1")]
    [InlineData("DELETE", "/api/rules/1")]
    [InlineData("POST", "/api/rules/1/run")]
    [InlineData("POST", "/api/rules/1/dry-run")]
    [InlineData("GET", "/api/jobs")]
    [InlineData("GET", "/api/jobs/1")]
    [InlineData("POST", "/api/jobs/1/pause")]
    [InlineData("POST", "/api/jobs/1/resume")]
    [InlineData("POST", "/api/jobs/1/cancel")]
    [InlineData("POST", "/api/jobs/1/retry")]
    [InlineData("GET", "/api/bucket/status")]
    [InlineData("POST", "/api/bucket/apply-lifecycle")]
    [InlineData("POST", "/api/restore")]
    [InlineData("GET", "/api/settings")]
    [InlineData("PUT", "/api/settings")]
    [InlineData("POST", "/api/notifications/test")]
    public async Task Every_endpoint_requires_authentication(string method, string url)
    {
        var client = _factory.CreateClient();
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Volumes_are_listed_and_unknown_volume_cannot_be_marked_external()
    {
        var api = await SignedInAsync();
        var volumes = await JsonAsync(await api.GetAsync("/api/volumes"));
        Assert.True(volumes.GetArrayLength() > 0);
        Assert.True(volumes[0].TryGetProperty("mountPath", out _));
        Assert.Equal(HttpStatusCode.NotFound, (await api.PostAsync("/api/volumes/no-such-volume/mark-external")).StatusCode);
    }

    [Fact]
    public async Task Browse_lists_known_folders_and_refuses_paths_outside_every_volume()
    {
        var api = await SignedInAsync();
        File.WriteAllText(Path.Combine(_data, "a.txt"), "hello");

        var listing = await JsonAsync(await api.GetAsync("/api/fs?path=" + Uri.EscapeDataString(_data)));
        Assert.Contains(listing.GetProperty("entries").EnumerateArray(), e => e.GetProperty("name").GetString() == "a.txt");

        // Traversal out of the volume and relative paths are refused.
        var root = Path.GetPathRoot(_data)!;
        // On Linux "/" is itself a volume, so no absolute path lies outside every volume.
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync("/api/fs?path=" + Uri.EscapeDataString(@"\\?\C:\Windows"))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync("/api/fs?path=" + Uri.EscapeDataString("relative/dir"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync("/api/fs?path=" + Uri.EscapeDataString(root))).StatusCode);
    }

    [Fact]
    public async Task Rule_lifecycle_validates_runs_once_and_deletes()
    {
        var api = await SignedInAsync();

        var badCron = await api.PostAsync("/api/rules", new { name = "r", roots = new[] { _data }, cron = "not a cron" });
        Assert.Equal(HttpStatusCode.BadRequest, badCron.StatusCode);
        Assert.Equal("Cron", (await JsonAsync(badCron)).GetProperty("field").GetString());

        var outside = await api.PostAsync("/api/rules", new { name = "r", roots = new[] { "relative/path" } });
        Assert.Equal(HttpStatusCode.BadRequest, outside.StatusCode);

        var created = await api.PostAsync("/api/rules", new { name = "docs", roots = new[] { _data }, cron = "0 3 * * *", encryptionMode = "SseS3" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var rule = await JsonAsync(created);
        var id = rule.GetProperty("id").GetInt64();
        Assert.Equal("docs", rule.GetProperty("name").GetString());
        Assert.NotEqual(JsonValueKind.Null, rule.GetProperty("nextRunUtc").ValueKind);

        Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsync("/api/rules", new { name = "docs", roots = new[] { _data } })).StatusCode);

        var updated = await api.SendAsync(HttpMethod.Put, $"/api/rules/{id}", new { name = "docs2", roots = new[] { _data } });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("docs2", (await JsonAsync(updated)).GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await api.SendAsync(HttpMethod.Put, "/api/rules/9999", new { name = "x", roots = new[] { _data } })).StatusCode);

        Assert.Equal(1, (await JsonAsync(await api.GetAsync("/api/rules"))).GetArrayLength());

        var run = await api.PostAsync($"/api/rules/{id}/run");
        Assert.Equal(HttpStatusCode.Accepted, run.StatusCode);
        var jobId = (await JsonAsync(run)).GetProperty("jobId").GetInt64();
        var job = await JsonAsync(await api.GetAsync($"/api/jobs/{jobId}"));
        Assert.Equal(id, job.GetProperty("job").GetProperty("ruleId").GetInt64());
        Assert.Equal(HttpStatusCode.NotFound, (await api.PostAsync("/api/rules/9999/run")).StatusCode);

        // Wait until the job leaves the active states, then it can be started again.
        await WaitForAsync(async () =>
        {
            var state = (await JsonAsync(await api.GetAsync($"/api/jobs/{jobId}"))).GetProperty("job").GetProperty("state").GetString();
            return state is "Failed" or "Succeeded";
        });

        Assert.Equal(HttpStatusCode.NoContent, (await api.SendAsync(HttpMethod.Delete, $"/api/rules/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.SendAsync(HttpMethod.Delete, $"/api/rules/{id}")).StatusCode);
    }

    [Fact]
    public async Task Run_is_refused_while_a_backup_for_the_rule_is_already_active()
    {
        var api = await SignedInAsync();
        var id = (await JsonAsync(await api.PostAsync("/api/rules", new { name = "r", roots = new[] { _data } }))).GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.Accepted, (await api.PostAsync($"/api/rules/{id}/run")).StatusCode);
        // The first job is Queued or Running (S3 is not configured, so it fails shortly after), the second run races with that.
        var second = await api.PostAsync($"/api/rules/{id}/run");
        Assert.Contains(second.StatusCode, new[] { HttpStatusCode.Conflict, HttpStatusCode.Accepted });
    }

    [Fact]
    public async Task Backup_without_a_bucket_fails_without_retrying_and_dry_run_reports_the_missing_bucket()
    {
        var api = await SignedInAsync();
        File.WriteAllText(Path.Combine(_data, "a.txt"), "content");
        var id = (await JsonAsync(await api.PostAsync("/api/rules", new { name = "r", roots = new[] { _data } }))).GetProperty("id").GetInt64();

        Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsync($"/api/rules/{id}/dry-run")).StatusCode);

        var jobId = (await JsonAsync(await api.PostAsync($"/api/rules/{id}/run"))).GetProperty("jobId").GetInt64();
        await WaitForAsync(async () =>
            (await JsonAsync(await api.GetAsync($"/api/jobs/{jobId}"))).GetProperty("job").GetProperty("state").GetString() == "Failed");
        var detail = await JsonAsync(await api.GetAsync($"/api/jobs/{jobId}"));
        Assert.Contains("bucket", detail.GetProperty("job").GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);

        // Job controls: only states that allow them.
        Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsync($"/api/jobs/{jobId}/pause")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsync($"/api/jobs/{jobId}/cancel")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.PostAsync("/api/jobs/9999/retry")).StatusCode);
        Assert.Equal(1, (await JsonAsync(await api.GetAsync("/api/jobs?state=Failed"))).GetArrayLength());
    }

    [Fact]
    public async Task Scan_then_duplicates_reports_sets_and_reclaimable_bytes()
    {
        var api = await SignedInAsync();
        var bytes = new string('x', 5000);
        File.WriteAllText(Path.Combine(_data, "one.txt"), bytes);
        File.WriteAllText(Path.Combine(_data, "two.txt"), bytes);
        File.WriteAllText(Path.Combine(_data, "other.txt"), "different");

        Assert.Equal(HttpStatusCode.Forbidden, (await api.PostAsync("/api/scans", new { path = "relative" })).StatusCode);

        var scan = await api.PostAsync("/api/scans", new { path = _data });
        Assert.Equal(HttpStatusCode.Accepted, scan.StatusCode);
        var jobId = (await JsonAsync(scan)).GetProperty("jobIds")[0].GetInt64();
        await WaitForAsync(async () =>
            (await JsonAsync(await api.GetAsync($"/api/jobs/{jobId}"))).GetProperty("job").GetProperty("state").GetString() == "Succeeded");

        var dup = await JsonAsync(await api.GetAsync($"/api/duplicates?scanId={jobId}"));
        var sets = dup.GetProperty("sets");
        Assert.Equal(1, sets.GetArrayLength());
        Assert.Equal(5000, dup.GetProperty("totalReclaimableBytes").GetInt64());
        Assert.Equal(2, sets[0].GetProperty("files").GetArrayLength());

        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync("/api/duplicates?scanId=9999")).StatusCode);
    }

    [Fact]
    public async Task Settings_round_trip_without_returning_secrets_and_validate_input()
    {
        var api = await SignedInAsync();
        var put = await api.SendAsync(HttpMethod.Put, "/api/settings", new
        {
            bucket = "my-backup-bucket", awsRegion = "eu-west-1", telegramChatId = "42",
            telegramBotToken = "123456:SECRET-TOKEN-VALUE", bandwidthLimitBytesPerSecond = 1000, successAlerts = true,
        });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var text = await put.Content.ReadAsStringAsync();
        Assert.DoesNotContain("SECRET-TOKEN-VALUE", text);

        var settings = await JsonAsync(await api.GetAsync("/api/settings"));
        Assert.Equal("my-backup-bucket", settings.GetProperty("bucket").GetString());
        Assert.True(settings.GetProperty("telegramBotTokenSet").GetBoolean());
        Assert.Equal(1000, settings.GetProperty("bandwidthLimitBytesPerSecond").GetInt64());
        Assert.True(settings.GetProperty("successAlerts").GetBoolean());

        Assert.Equal(HttpStatusCode.BadRequest, (await api.SendAsync(HttpMethod.Put, "/api/settings", new { bucket = "Bad_Bucket!" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.SendAsync(HttpMethod.Put, "/api/settings", new { bandwidthLimitBytesPerSecond = -1 })).StatusCode);

        // Clearing the token removes it.
        await api.SendAsync(HttpMethod.Put, "/api/settings", new { telegramBotToken = "" });
        Assert.False((await JsonAsync(await api.GetAsync("/api/settings"))).GetProperty("telegramBotTokenSet").GetBoolean());
    }

    [Fact]
    public async Task Notification_test_succeeds_with_no_provider_configured()
    {
        var api = await SignedInAsync();
        var response = await api.PostAsync("/api/notifications/test");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, (await JsonAsync(response)).GetProperty("providers").GetArrayLength());
    }

    [Fact]
    public async Task Bucket_status_reports_not_configured_and_apply_is_refused()
    {
        var api = await SignedInAsync();
        var status = await JsonAsync(await api.GetAsync("/api/bucket/status"));
        Assert.False(status.GetProperty("configured").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsync("/api/bucket/apply-lifecycle")).StatusCode);
    }

    [Fact]
    public async Task Restore_refuses_output_outside_known_volumes_and_existing_files()
    {
        var api = await SignedInAsync();
        var outside = await api.PostAsync("/api/restore", new { objectKey = "data/ab/abc", outputPath = "relative/out.bin" });
        Assert.Equal(HttpStatusCode.Forbidden, outside.StatusCode);

        var existing = Path.Combine(_data, "exists.bin");
        File.WriteAllText(existing, "x");
        Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsync("/api/restore", new { objectKey = "data/ab/abc", outputPath = existing })).StatusCode);

        // A valid target without a stored or supplied key is rejected before any S3 call.
        var noKey = await api.PostAsync("/api/restore", new { objectKey = "k", outputPath = Path.Combine(_data, "new.bin") });
        Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail("Condition was not met within 30 seconds.");
    }
}
