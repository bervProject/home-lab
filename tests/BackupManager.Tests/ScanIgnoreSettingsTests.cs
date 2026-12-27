using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BackupManager.Core.Data;
using BackupManager.Core.Rules;
using BackupManager.Core.Volumes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Tests;

/// <summary>Persistence of SkipVcs and RespectIgnoreFiles: defaults, EF round trip, omit semantics, migration.</summary>
public sealed class ScanIgnoreSettingsTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-ignset-" + Guid.NewGuid().ToString("N"));
    private readonly string _mount;
    private ServiceProvider _sp = null!;

    public ScanIgnoreSettingsTests() => _mount = Path.Combine(_dir, "vol");

    private sealed class FakeVolumes(string mount) : IVolumeProvider
    {
        public Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VolumeInfo>>([new VolumeInfo("uuid-1", "Data", mount, false, 100, 50)]);
    }

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_mount);
        _sp = new ServiceCollection()
            .AddBackupManagerDatabase(Path.Combine(_dir, "test.db"))
            .AddSingleton<IVolumeProvider>(new FakeVolumes(_mount))
            .AddBackupRules()
            .BuildServiceProvider();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _sp.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private BackupRuleInput Input(bool? skipVcs = null, bool? respect = null) => new(
        "docs", [Path.Combine(_mount, "docs")], null, null, null, false, false, EncryptionMode.SseS3, "",
        skipVcs, respect);

    [Fact]
    public void New_entity_defaults_both_settings_to_true()
    {
        var rule = new BackupRule();
        Assert.True(rule.SkipVcs);
        Assert.True(rule.RespectIgnoreFiles);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Settings_round_trip_through_EF(bool skipVcs, bool respect)
    {
        await _sp.MigrateBackupManagerDatabaseAsync();
        var factory = _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>();
        long id;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var rule = new BackupRule { Name = "r", SkipVcs = skipVcs, RespectIgnoreFiles = respect };
            db.BackupRules.Add(rule);
            await db.SaveChangesAsync();
            id = rule.Id;
        }
        await using var read = await factory.CreateDbContextAsync();
        var loaded = await read.BackupRules.AsNoTracking().SingleAsync(r => r.Id == id);
        Assert.Equal(skipVcs, loaded.SkipVcs);
        Assert.Equal(respect, loaded.RespectIgnoreFiles);
    }

    [Fact]
    public async Task Create_with_omitted_settings_stores_true()
    {
        await _sp.MigrateBackupManagerDatabaseAsync();
        var svc = _sp.GetRequiredService<IBackupRuleService>();
        var saved = await svc.CreateAsync(Input());
        var loaded = (await svc.GetAsync(saved.Id))!;
        Assert.True(loaded.SkipVcs);
        Assert.True(loaded.RespectIgnoreFiles);
    }

    [Fact]
    public async Task Create_with_explicit_false_stores_false()
    {
        await _sp.MigrateBackupManagerDatabaseAsync();
        var svc = _sp.GetRequiredService<IBackupRuleService>();
        var saved = await svc.CreateAsync(Input(false, false));
        var loaded = (await svc.GetAsync(saved.Id))!;
        Assert.False(loaded.SkipVcs);
        Assert.False(loaded.RespectIgnoreFiles);
    }

    [Fact]
    public async Task Update_with_omitted_settings_keeps_stored_values_and_explicit_values_replace_them()
    {
        await _sp.MigrateBackupManagerDatabaseAsync();
        var svc = _sp.GetRequiredService<IBackupRuleService>();
        var saved = await svc.CreateAsync(Input(false, false));

        await svc.UpdateAsync(saved.Id, Input());
        var kept = (await svc.GetAsync(saved.Id))!;
        Assert.False(kept.SkipVcs);
        Assert.False(kept.RespectIgnoreFiles);

        await svc.UpdateAsync(saved.Id, Input(true, null));
        var changed = (await svc.GetAsync(saved.Id))!;
        Assert.True(changed.SkipVcs);
        Assert.False(changed.RespectIgnoreFiles);
    }

    [Fact]
    public async Task Migration_sets_both_settings_true_on_existing_rows()
    {
        var factory = _sp.GetRequiredService<IDbContextFactory<BackupDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261226083554_InitialCreate");
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO BackupRules (Name, Includes, Excludes, WatchEnabled, CatchUp, EncryptionMode, DestPrefix) " +
                "VALUES ('old', '[]', '[]', 0, 0, 'SseS3', '')");
            await migrator.MigrateAsync();
        }

        await using var read = await factory.CreateDbContextAsync();
        var old = await read.BackupRules.AsNoTracking().SingleAsync(r => r.Name == "old");
        Assert.True(old.SkipVcs);
        Assert.True(old.RespectIgnoreFiles);
    }
}

/// <summary>Rules API carries both settings (Requirements 6.3, 6.4).</summary>
[Collection("Host")]
public sealed class ScanIgnoreSettingsApiTests : IDisposable
{
    private const string Password = "correct horse battery";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-ignapi-" + Guid.NewGuid().ToString("N"));
    private readonly string _data;
    private readonly WebApplicationFactory<Program> _factory;

    public ScanIgnoreSettingsApiTests()
    {
        _data = Path.Combine(_dir, "data");
        Directory.CreateDirectory(_data);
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

    private async Task<(HttpClient Client, string Token)> SignedInAsync()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var status = (await client.GetFromJsonAsync<Status>("/api/auth/status"))!;
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/setup") { Content = JsonContent.Create(new { Password }) };
        req.Headers.Add("X-CSRF-TOKEN", status.CsrfToken);
        var response = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (client, (await response.Content.ReadFromJsonAsync<Status>())!.CsrfToken);
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, string token, HttpMethod method, string url, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        req.Headers.Add("X-CSRF-TOKEN", token);
        var response = await client.SendAsync(req);
        Assert.True(response.IsSuccessStatusCode, $"{method} {url} returned {response.StatusCode}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Omitted_settings_default_to_true_on_create_and_are_kept_on_update_and_returned_by_get()
    {
        var (client, token) = await SignedInAsync();

        var created = await SendAsync(client, token, HttpMethod.Post, "/api/rules", new { name = "a", roots = new[] { _data } });
        Assert.True(created.GetProperty("skipVcs").GetBoolean());
        Assert.True(created.GetProperty("respectIgnoreFiles").GetBoolean());
        var id = created.GetProperty("id").GetInt64();

        var off = await SendAsync(client, token, HttpMethod.Put, $"/api/rules/{id}",
            new { name = "a", roots = new[] { _data }, skipVcs = false, respectIgnoreFiles = false });
        Assert.False(off.GetProperty("skipVcs").GetBoolean());
        Assert.False(off.GetProperty("respectIgnoreFiles").GetBoolean());

        var omitted = await SendAsync(client, token, HttpMethod.Put, $"/api/rules/{id}", new { name = "a2", roots = new[] { _data } });
        Assert.False(omitted.GetProperty("skipVcs").GetBoolean());
        Assert.False(omitted.GetProperty("respectIgnoreFiles").GetBoolean());

        var single = await SendAsync(client, token, HttpMethod.Get, $"/api/rules/{id}");
        Assert.False(single.GetProperty("skipVcs").GetBoolean());
        Assert.False(single.GetProperty("respectIgnoreFiles").GetBoolean());

        var list = await SendAsync(client, token, HttpMethod.Get, "/api/rules");
        var item = Assert.Single(list.EnumerateArray());
        Assert.False(item.GetProperty("skipVcs").GetBoolean());
        Assert.False(item.GetProperty("respectIgnoreFiles").GetBoolean());
    }

    [Fact]
    public async Task Create_with_explicit_false_returns_false()
    {
        var (client, token) = await SignedInAsync();
        var created = await SendAsync(client, token, HttpMethod.Post, "/api/rules",
            new { name = "b", roots = new[] { _data }, skipVcs = false });
        Assert.False(created.GetProperty("skipVcs").GetBoolean());
        Assert.True(created.GetProperty("respectIgnoreFiles").GetBoolean());
    }
}
