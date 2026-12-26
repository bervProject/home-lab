using BackupManager.Core.Encryption;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;

namespace BackupManager.Tests;

public class EncryptionRoundTripPropertyTests
{
    private sealed record Case(byte[] Content, byte[] Key, int ChunkSize);

    // Content lengths cluster around chunk boundaries (0, n*chunk-1, n*chunk, n*chunk+1) as well as arbitrary sizes.
    private static Gen<Case> CaseGen()
    {
        return
            from chunk in Gen.Choose(1, 16)
            from lenKind in Gen.Choose(0, 3)
            from multiple in Gen.Choose(0, 6)
            from offset in Gen.Choose(-1, 1)
            from anyLen in Gen.Choose(0, 120)
            let len = lenKind == 0 ? anyLen : Math.Max(0, multiple * chunk + offset)
            from content in Gen.ArrayOf(Gen.Choose(0, 255).Select(i => (byte)i), len)
            from key in Gen.ArrayOf(Gen.Choose(0, 255).Select(i => (byte)i), ChunkedEncryption.KeySize)
            select new Case(content, key, chunk);
    }

    /// <summary>
    /// Feature: local-disk-backup-manager, Property 17: Client-side encryption round trip.
    /// **Validates: Requirements 8.2, 8.3, 8.7**
    /// </summary>
    [Property(MaxTest = 100)]
    public Property Encrypt_Then_Decrypt_Returns_Original_Bytes()
    {
        return Prop.ForAll(CaseGen().ToArbitrary(), c =>
        {
            using var input = new MemoryStream(c.Content);
            using var encrypted = new MemoryStream();
            ChunkedEncryption.EncryptAsync(input, encrypted, c.Key, c.ChunkSize).GetAwaiter().GetResult();

            encrypted.Position = 0;
            using var decrypted = new MemoryStream();
            ChunkedEncryption.DecryptAsync(encrypted, decrypted, c.Key).GetAwaiter().GetResult();

            return decrypted.ToArray().SequenceEqual(c.Content);
        });
    }
}
