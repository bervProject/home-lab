using BackupManager.Core.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _keyDir = Path.Combine(Path.GetTempPath(), "bm-keys-" + Guid.NewGuid().ToString("N"));
    private readonly InMemorySettingRepository _repo = new();

    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISettingRepository>(_repo);
        services.AddBackupManagerSettings(_keyDir);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Secret_round_trips_and_is_not_stored_in_plaintext()
    {
        using var sp = Build();
        var store = sp.GetRequiredService<ISettingsStore>();

        await store.SetSecretAsync("telegram.token", "123:ABC-secret");

        var raw = await _repo.GetAsync("telegram.token");
        Assert.NotNull(raw);
        Assert.StartsWith(SettingsStore.SecretPrefix, raw);
        Assert.DoesNotContain("123:ABC-secret", raw);
        Assert.Equal("123:ABC-secret", await store.GetSecretAsync("telegram.token"));
    }

    [Fact]
    public async Task Secret_survives_a_new_service_provider_using_the_same_key_ring()
    {
        using (var sp = Build())
            await sp.GetRequiredService<ISettingsStore>().SetSecretAsync("k", "value");

        using var sp2 = Build();
        Assert.Equal("value", await sp2.GetRequiredService<ISettingsStore>().GetSecretAsync("k"));
    }

    [Fact]
    public async Task Plain_values_round_trip_and_missing_keys_return_null()
    {
        using var sp = Build();
        var store = sp.GetRequiredService<ISettingsStore>();

        await store.SetAsync("bucket", "my-bucket");

        Assert.Equal("my-bucket", await store.GetAsync("bucket"));
        Assert.Null(await store.GetAsync("missing"));
        Assert.Null(await store.GetSecretAsync("missing"));
        Assert.True(await store.RemoveAsync("bucket"));
        Assert.Null(await store.GetAsync("bucket"));
    }

    [Fact]
    public async Task Reading_a_secret_as_plain_or_a_plain_value_as_secret_is_rejected()
    {
        using var sp = Build();
        var store = sp.GetRequiredService<ISettingsStore>();
        await store.SetSecretAsync("s", "x");
        await store.SetAsync("p", "y");

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetAsync("s"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetSecretAsync("p"));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SetAsync("q", SettingsStore.SecretPrefix + "abc"));
    }

    [Fact]
    public async Task Key_ring_is_persisted_and_restricted_on_this_platform()
    {
        using var sp = Build();
        await sp.GetRequiredService<ISettingsStore>().SetSecretAsync("k", "v");

        var files = Directory.GetFiles(_keyDir, "key-*.xml");
        Assert.NotEmpty(files);

        if (OperatingSystem.IsWindows())
        {
            // DPAPI: key material must be encrypted, not stored as a plain masterKey element.
            Assert.All(files, f => Assert.Contains("dpapi", File.ReadAllText(f), StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            AssertUnixModes(files, _keyDir);
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void AssertUnixModes(string[] files, string dir)
    {
        foreach (var f in files)
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(f));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
    }

    public void Dispose()
    {
        try { Directory.Delete(_keyDir, recursive: true); } catch { /* best effort */ }
    }
}
