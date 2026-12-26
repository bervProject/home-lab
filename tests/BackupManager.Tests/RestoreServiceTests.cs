using System.Security.Cryptography;
using BackupManager.Core.Encryption;
using BackupManager.Core.Storage;

namespace BackupManager.Tests;

public class RestoreServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("restore-").FullName;

    private sealed class FakeReader(Dictionary<string, byte[]> objects) : IS3ObjectReader
    {
        public Task<Stream> GetObjectAsync(string key, CancellationToken ct) =>
            objects.TryGetValue(key, out var b)
                ? Task.FromResult<Stream>(new MemoryStream(b))
                : throw new S3ObjectNotFoundException(key);
    }

    private static async Task<byte[]> EncryptAsync(byte[] plain, byte[] key)
    {
        var ms = new MemoryStream();
        await ChunkedEncryption.EncryptAsync(new MemoryStream(plain), ms, key, chunkSize: 1024);
        return ms.ToArray();
    }

    [Fact]
    public async Task Restore_round_trips_plaintext()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var plain = RandomNumberGenerator.GetBytes(5000);
        var svc = new RestoreService(new FakeReader(new() { ["o"] = await EncryptAsync(plain, key) }));
        var path = Path.Combine(_dir, "out.bin");
        await svc.RestoreAsync("o", path, key);
        Assert.Equal(plain, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Wrong_key_leaves_no_file()
    {
        var plain = RandomNumberGenerator.GetBytes(3000);
        var svc = new RestoreService(new FakeReader(new() { ["o"] = await EncryptAsync(plain, RandomNumberGenerator.GetBytes(32)) }));
        var path = Path.Combine(_dir, "out.bin");
        await Assert.ThrowsAsync<KeyException>(() => svc.RestoreAsync("o", path, RandomNumberGenerator.GetBytes(32)));
        Assert.Empty(Directory.GetFileSystemEntries(_dir));
    }

    [Fact]
    public async Task Cli_returns_nonzero_on_wrong_key_and_writes_nothing()
    {
        var plain = RandomNumberGenerator.GetBytes(100);
        var reader = new FakeReader(new() { ["o"] = await EncryptAsync(plain, RandomNumberGenerator.GetBytes(32)) });
        var path = Path.Combine(_dir, "cli.bin");
        var badKey = MasterKeyService.Format(RandomNumberGenerator.GetBytes(32));
        var err = new StringWriter();
        var code = await RestoreCli.RunAsync(["restore", "--object", "o", "--out", path],
            n => n == RestoreCli.KeyEnvVar ? badKey : null, reader, new StringWriter(), err);
        Assert.Equal(3, code);
        Assert.Empty(Directory.GetFileSystemEntries(_dir));
    }

    public void Dispose() => Directory.Delete(_dir, true);
}
