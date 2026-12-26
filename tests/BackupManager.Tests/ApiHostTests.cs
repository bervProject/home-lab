using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Tests;

/// <summary>
/// The real host under WebApplicationFactory: authentication on every mapped endpoint, lockout, job actions,
/// and SignalR events (task 15.3).
/// </summary>
[Collection("Host")]
public sealed class ApiHostTests : IDisposable
{
    private const string Password = "correct horse battery";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-host-" + Guid.NewGuid().ToString("N"));
    private readonly ControlledHandler _handler = new();
    private readonly WebApplicationFactory<Program> _factory;

    public ApiHostTests()
    {
        Directory.CreateDirectory(_dir);
        // Program reads these while building, before WebApplicationFactory overrides apply, so use env vars.
        Environment.SetEnvironmentVariable("BackupManager__DatabasePath", Path.Combine(_dir, "t.db"));
        Environment.SetEnvironmentVariable("BackupManager__KeyDirectory", Path.Combine(_dir, "keys"));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.ConfigureServices(s => s.AddSingleton<IJobHandler>(_handler));
        });
    }

    public void Dispose()
    {
        _factory.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>Restore Jobs have no production handler yet. This one runs until told to stop, so the controls can be exercised.</summary>
    private sealed class ControlledHandler : IJobHandler
    {
        public JobType Type => JobType.Restore;
        public IJobEventPublisher? Publisher { get; set; }
        public volatile bool FailFirstRun;
        public volatile bool Complete;
        private readonly ConcurrentDictionary<long, int> _runs = new();

        public async Task<JobResult> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
        {
            var run = _runs.AddOrUpdate(context.JobId, 1, (_, n) => n + 1);
            if (FailFirstRun && run == 1) return JobResult.Failed("boom");
            if (Publisher is not null)
                await Publisher.PublishLogAsync(context.JobId, JobEventLevel.Information, "working on it", cancellationToken);
            var progress = new JobProgressSnapshot(10, 100, 1, 2, "a.txt", 1.5, null).ToJson();
            while (true)
            {
                if (Complete) return JobResult.Succeeded;
                await Task.Delay(30, cancellationToken);
                if (!await context.CompleteItemAsync("cp", progress, cancellationToken)) return JobResult.Paused;
            }
        }
    }

    private sealed record Status(bool SetupRequired, bool Authenticated, string CsrfToken);

    private sealed class Session(HttpClient client, string csrf, string cookie)
    {
        public HttpClient Client { get; } = client;
        public string Cookie { get; } = cookie;

        public Task<HttpResponseMessage> PostAsync(string url, object? body = null)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body ?? new { }) };
            req.Headers.Add("X-CSRF-TOKEN", csrf);
            return Client.SendAsync(req);
        }
    }

    private async Task<Session> SignedInAsync()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var status = (await client.GetFromJsonAsync<Status>("/api/auth/status"))!;
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/setup") { Content = JsonContent.Create(new { Password }) };
        req.Headers.Add("X-CSRF-TOKEN", status.CsrfToken);
        var response = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var signedIn = (await response.Content.ReadFromJsonAsync<Status>())!;
        var cookie = response.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).Single(c => c.StartsWith("bm.session=", StringComparison.Ordinal));
        _handler.Publisher = _factory.Services.GetRequiredService<IJobEventPublisher>();
        return new Session(client, signedIn.CsrfToken, cookie);
    }

    private async Task<long> EnqueueRestoreJobAsync()
        => await _factory.Services.GetRequiredService<IJobQueue>().EnqueueAsync(JobType.Restore, null, JobTrigger.Manual);

    private static async Task<string> StateAsync(Session s, long jobId)
    {
        var json = await s.Client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
        return json.GetProperty("job").GetProperty("state").GetString()!;
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out waiting for {what}.");
    }

    private static Task WaitForStateAsync(Session s, long jobId, string state)
        => WaitForAsync(async () => await StateAsync(s, jobId) == state, $"job {jobId} to reach {state}");

    // ---- Host startup and authentication ----

    [Fact]
    public async Task Real_host_starts_with_all_services_resolvable()
    {
        var response = await _factory.CreateClient().GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sp = _factory.Services;
        Assert.NotNull(sp.GetRequiredService<BackupManager.Core.Volumes.IVolumeProvider>());
        Assert.NotNull(sp.GetRequiredService<BackupManager.Host.Hubs.JobsSnapshotService>());
        Assert.NotNull(sp.GetRequiredService<IJobController>());
    }

    [Fact]
    public async Task Every_mapped_endpoint_requires_authentication_except_the_anonymous_allowlist()
    {
        var endpoints = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        var anonymous = endpoints.Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            .Select(e => e.RoutePattern.RawText).ToHashSet();

        // Only these may be reached without a session. The SPA fallback is a catch-all pattern.
        var expectedAnonymous = new HashSet<string?> { "/api/auth/status", "/api/auth/setup", "/api/auth/login", "/healthz" };
        Assert.True(expectedAnonymous.IsSubsetOf(anonymous));
        Assert.All(anonymous.Except(expectedAnonymous), p => Assert.Contains("{*", p));

        var client = _factory.CreateClient();
        var checkedCount = 0;
        foreach (var endpoint in endpoints)
        {
            var pattern = endpoint.RoutePattern.RawText!;
            if (anonymous.Contains(pattern)) continue;

            var url = System.Text.RegularExpressions.Regex.Replace(pattern, @"\{[^}]+\}", "1");
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"];
            foreach (var method in methods)
            {
                var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
                Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{method} {pattern} returned {(int)response.StatusCode}");
                checkedCount++;
            }
        }
        Assert.True(checkedCount >= 25, $"Only {checkedCount} endpoint/method pairs were checked.");

        // The hub handshake is protected too.
        Assert.Contains(endpoints, e => e.RoutePattern.RawText == "/hubs/jobs/negotiate");
    }

    [Fact]
    public async Task Unauthenticated_requests_to_unknown_api_paths_are_unauthorized()
    {
        var response = await _factory.CreateClient().GetAsync("/api/does-not-exist");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Successful_login_resets_the_failure_count_and_five_failures_lock_out()
    {
        var session = await SignedInAsync();
        var c = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        async Task<HttpResponseMessage> LoginAsync(string password)
        {
            var token = (await c.GetFromJsonAsync<Status>("/api/auth/status"))!.CsrfToken;
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new { Password = password }) };
            req.Headers.Add("X-CSRF-TOKEN", token);
            return await c.SendAsync(req);
        }

        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync("wrong password!")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(Password)).StatusCode);
        // The count restarted, so four more failures are still plain 401s.
        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync("wrong password!")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync("wrong password!")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(Password)).StatusCode);
        Assert.NotNull(session);
    }

    // ---- Job actions ----

    [Fact]
    public async Task Job_pause_resume_and_cancel_follow_the_state_machine()
    {
        var s = await SignedInAsync();
        var id = await EnqueueRestoreJobAsync();
        await WaitForStateAsync(s, id, "Running");

        Assert.Equal(HttpStatusCode.Conflict, (await s.PostAsync($"/api/jobs/{id}/resume")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await s.PostAsync($"/api/jobs/{id}/retry")).StatusCode);

        Assert.Equal(HttpStatusCode.Accepted, (await s.PostAsync($"/api/jobs/{id}/pause")).StatusCode);
        await WaitForStateAsync(s, id, "Paused");
        Assert.Equal(HttpStatusCode.Conflict, (await s.PostAsync($"/api/jobs/{id}/pause")).StatusCode);

        Assert.Equal(HttpStatusCode.Accepted, (await s.PostAsync($"/api/jobs/{id}/resume")).StatusCode);
        await WaitForStateAsync(s, id, "Running");

        Assert.Equal(HttpStatusCode.Accepted, (await s.PostAsync($"/api/jobs/{id}/cancel")).StatusCode);
        await WaitForStateAsync(s, id, "Cancelled");
        Assert.Equal(HttpStatusCode.Conflict, (await s.PostAsync($"/api/jobs/{id}/cancel")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await s.PostAsync($"/api/jobs/{id}/retry")).StatusCode);
    }

    [Fact]
    public async Task Failed_job_can_be_retried_and_then_completes()
    {
        var s = await SignedInAsync();
        _handler.FailFirstRun = true;
        var id = await EnqueueRestoreJobAsync();
        await WaitForStateAsync(s, id, "Failed");

        var detail = await s.Client.GetFromJsonAsync<JsonElement>($"/api/jobs/{id}");
        Assert.Equal("boom", detail.GetProperty("job").GetProperty("error").GetString());

        Assert.Equal(HttpStatusCode.Accepted, (await s.PostAsync($"/api/jobs/{id}/retry")).StatusCode);
        await WaitForStateAsync(s, id, "Running");
        Assert.Equal(HttpStatusCode.Conflict, (await s.PostAsync($"/api/jobs/{id}/retry")).StatusCode);

        _handler.Complete = true;
        await WaitForStateAsync(s, id, "Succeeded");
    }

    // ---- SignalR ----

    private HubConnection BuildHub(Session s) => new HubConnectionBuilder()
        .WithUrl(new Uri(_factory.Server.BaseAddress, "/hubs/jobs"), o =>
        {
            o.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
            o.Transports = HttpTransportType.LongPolling;
            o.Headers["Cookie"] = s.Cookie;
        })
        .Build();

    [Fact]
    public async Task Hub_rejects_unauthenticated_clients()
    {
        var anonymous = new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, "/hubs/jobs"), o =>
            {
                o.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
            }).Build();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => anonymous.StartAsync());
    }

    [Fact]
    public async Task Hub_sends_a_snapshot_on_connect_and_pushes_job_events()
    {
        var s = await SignedInAsync();
        var existing = await EnqueueRestoreJobAsync();
        await WaitForStateAsync(s, existing, "Running");

        var received = new ConcurrentQueue<(string Name, JsonElement Payload)>();
        await using var hub = BuildHub(s);
        foreach (var name in new[] { "Snapshot", "JobUpdated", "JobProgress", "LogAppended" })
            hub.On<JsonElement>(name, payload => received.Enqueue((name, payload.Clone())));
        await hub.StartAsync();

        await WaitForAsync(() => Task.FromResult(received.Any(r => r.Name == "Snapshot")), "the connect snapshot");
        var snapshot = received.First(r => r.Name == "Snapshot").Payload;
        Assert.Contains(snapshot.GetProperty("jobs").EnumerateArray(), j => j.GetProperty("id").GetInt64() == existing);
        Assert.Equal(JsonValueKind.Array, snapshot.GetProperty("volumes").ValueKind);

        var id = await EnqueueRestoreJobAsync();
        await WaitForAsync(() => Task.FromResult(
            received.Any(r => r.Name == "JobUpdated" && r.Payload.GetProperty("jobId").GetInt64() == id)
            && received.Any(r => r.Name == "JobProgress" && r.Payload.GetProperty("jobId").GetInt64() == id)
            && received.Any(r => r.Name == "LogAppended" && r.Payload.GetProperty("jobId").GetInt64() == id)),
            "JobUpdated, JobProgress and LogAppended for the new job");

        var progress = received.First(r => r.Name == "JobProgress" && r.Payload.GetProperty("jobId").GetInt64() == id).Payload;
        Assert.Equal(10, progress.GetProperty("progress").GetProperty("bytesDone").GetInt64());
        var log = received.First(r => r.Name == "LogAppended" && r.Payload.GetProperty("jobId").GetInt64() == id).Payload;
        Assert.Equal("working on it", log.GetProperty("message").GetString());

        // A state change made through the API is pushed as well.
        Assert.Equal(HttpStatusCode.Accepted, (await s.PostAsync($"/api/jobs/{id}/cancel")).StatusCode);
        await WaitForAsync(() => Task.FromResult(received.Any(r => r.Name == "JobUpdated"
            && r.Payload.GetProperty("jobId").GetInt64() == id && IsState(r.Payload, "Cancelled"))), "JobUpdated Cancelled");
    }

    // The hub serializes enums as numbers by default (JobState.Cancelled == 5), or as names if configured.
    private static bool IsState(JsonElement payload, string name)
    {
        var state = payload.GetProperty("state");
        return state.ValueKind == JsonValueKind.String
            ? state.GetString() == name
            : state.GetInt32() == (int)Enum.Parse<JobState>(name);
    }

    [Fact]
    public async Task Hub_sends_a_fresh_snapshot_after_reconnect()
    {
        var s = await SignedInAsync();
        var snapshots = new ConcurrentQueue<JsonElement>();
        await using var hub = BuildHub(s);
        hub.On<JsonElement>("Snapshot", p => snapshots.Enqueue(p.Clone()));
        await hub.StartAsync();
        await WaitForAsync(() => Task.FromResult(snapshots.Count == 1), "first snapshot");

        await hub.StopAsync();
        var id = await EnqueueRestoreJobAsync();
        await hub.StartAsync();
        await WaitForAsync(() => Task.FromResult(snapshots.Count == 2), "snapshot after reconnect");
        Assert.Contains(snapshots.Last().GetProperty("jobs").EnumerateArray(), j => j.GetProperty("id").GetInt64() == id);
    }
}
