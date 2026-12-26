using BackupManager.Core.Encryption;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;

namespace BackupManager.Tests;

public class WrongKeyPropertyTests
{
    private sealed record Case(byte[] Plain, byte[] MasterKey, byte[] WrongKey, int ChunkSize);

    private static Gen<Case> CaseGen()
    {
        var gen =
            from plain in Gen.Choose(0, 3000).SelectMany(n => Gen.ArrayOf(Gen.Choose(0, 255).Select(i => (byte)i), n))
            from master in Gen.ArrayOf(Gen.Choose(0, 255).Select(i => (byte)i), 32)
            from wrong in Gen.ArrayOf(Gen.Choose(0, 255).Select(i => (byte)i), 32)
            from chunk in Gen.Choose(16, 1024)
            select new Case(plain, master, master.SequenceEqual(wrong) ? FlipFirst(wrong) : wrong, chunk);
        return gen;
    }

    private static byte[] FlipFirst(byte[] k)
    {
        var c = (byte[])k.Clone();
        c[0] ^= 0xFF;
        return c;
    }

    /// <summary>
    /// Feature: local-disk-backup-manager, Property 18: Wrong key fails without output.
    /// **Validates: Requirements 8.8**
    /// </summary>
    [Property(MaxTest = 100)]
    public Property Wrong_key_throws_KeyException_and_writes_no_file()
    {
        return Prop.ForAll(CaseGen().ToArbitrary(), c =>
        {
            var dir = Directory.CreateTempSubdirectory("wrongkey-").FullName;
            try
            {
                using var enc = new MemoryStream();
                ChunkedEncryption.EncryptAsync(new MemoryStream(c.Plain), enc, c.MasterKey, c.ChunkSize)
                    .GetAwaiter().GetResult();
                enc.Position = 0;

                var outPath = Path.Combine(dir, "out.bin");
                var threw = false;
                try
                {
                    ChunkedEncryption.DecryptToFileAsync(enc, outPath, c.WrongKey).GetAwaiter().GetResult();
                }
                catch (KeyException)
                {
                    threw = true;
                }

                return threw
                    && !File.Exists(outPath)
                    && Directory.GetFileSystemEntries(dir).Length == 0;
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        });
    }
}
