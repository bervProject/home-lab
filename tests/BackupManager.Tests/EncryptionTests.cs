using System.Security.Cryptography;
using BackupManager.Core.Encryption;
using BackupManager.Core.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Tests;

public sealed class EncryptionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bm-enc-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static async Task<byte[]> EncryptAsync(byte[] data, byte[] key, int chunk)
    {
        using var output = new MemoryStream();
        await ChunkedEncryption.EncryptAsync(new MemoryStream(data), output, key, chunk);
        return output.ToArray();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(32)]
    [InlineData(100)]
    public async Task Round_trips_across_chunk_boundaries(int length)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var data = RandomNumberGenerator.GetBytes(length);
        var encrypted = await EncryptAsync(data, key, 16);

        using var output = new MemoryStream();
        await ChunkedEncryption.DecryptAsync(new MemoryStream(encrypted), output, key);
        Assert.Equal(data, output.ToArray());
    }

    [Fact]
    public async Task Wrong_key_throws_KeyException_and_writes_no_file()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var encrypted = await EncryptAsync(RandomNumberGenerator.GetBytes(100), key, 16);
        var path = Path.Combine(_dir, "out.bin");

        await Assert.ThrowsAsync<KeyException>(() =>
            ChunkedEncryption.DecryptToFileAsync(new MemoryStream(encrypted), path, RandomNumberGenerator.GetBytes(32)));

        Assert.False(File.Exists(path));
        Assert.False(Directory.Exists(_dir)); // nothing was created at all
    }

    [Fact]
    public async Task Truncated_or_tampered_object_fails_and_leaves_no_file()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var encrypted = await EncryptAsync(RandomNumberGenerator.GetBytes(100), key, 16);
        var path = Path.Combine(_dir, "out.bin");

        var truncated = encrypted[..^(16 + 16)]; // drop the final chunk
        await Assert.ThrowsAsync<EncryptedDataException>(() =>
            ChunkedEncryption.DecryptToFileAsync(new MemoryStream(truncated), path, key));

        var tampered = (byte[])encrypted.Clone();
        tampered[ChunkedEncryption.HeaderSize + 3] ^= 1;
        await Assert.ThrowsAsync<EncryptedDataException>(() =>
            ChunkedEncryption.DecryptToFileAsync(new MemoryStream(tampered), path, key));

        Assert.Empty(Directory.GetFileSystemEntries(_dir));
    }

    [Fact]
    public async Task Object_name_is_deterministic_and_depends_on_content_and_key()
    {
        var k1 = RandomNumberGenerator.GetBytes(32);
        var k2 = RandomNumberGenerator.GetBytes(32);
        var a = "hello"u8.ToArray();

        Assert.Equal(ObjectNamer.ComputeHash(a, k1), ObjectNamer.ComputeHash(a, k1));
        Assert.Equal(ObjectNamer.ComputeHash(a, k1), await ObjectNamer.ComputeHashAsync(new MemoryStream(a), k1));
        Assert.NotEqual(ObjectNamer.ComputeHash(a, k1), ObjectNamer.ComputeHash(a, k2));
        Assert.NotEqual(ObjectNamer.ComputeHash(a, k1), ObjectNamer.ComputeHash("hellp"u8, k1));
    }

    [Fact]
    public async Task Master_key_is_generated_once_displayed_once_and_stored_as_a_secret()
    {
        var repo = new InMemorySettingRepository();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISettingRepository>(repo);
        services.AddBackupManagerSettings(_dir);
        services.AddBackupManagerEncryption();
        using var sp = services.BuildServiceProvider();
        var svc = sp.GetRequiredService<MasterKeyService>();

        var first = await svc.GetOrCreateAsync();
        Assert.True(first.IsNew);
        Assert.Equal(first.Key, MasterKeyService.Parse(first.DisplayKey!));

        var raw = await repo.GetAsync(MasterKeyService.SettingKey);
        Assert.StartsWith(SettingsStore.SecretPrefix, raw);
        Assert.DoesNotContain(first.DisplayKey!, raw);

        var second = await svc.GetOrCreateAsync();
        Assert.False(second.IsNew);
        Assert.Equal(first.Key, second.Key);
    }
}
