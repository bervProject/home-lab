using BackupManager.Core.Encryption;
using FsCheck.Xunit;

namespace BackupManager.Tests;

public class ObjectNamerPropertyTests
{
    // Feature: local-disk-backup-manager, Property 19: Keyed object names
    private static byte[] Bytes(Random rng, int length)
    {
        var b = new byte[length];
        rng.NextBytes(b);
        return b;
    }

    /// <summary>**Validates: Requirements 8.4**</summary>
    [Property(MaxTest = 200)]
    public bool ObjectNames_AreDeterministic_ContentSensitive_AndKeyed(int seed)
    {
        var rng = new Random(seed);
        var content = Bytes(rng, rng.Next(0, 4096));
        var key = Bytes(rng, ChunkedEncryption.KeySize);
        var otherKey = Bytes(rng, ChunkedEncryption.KeySize);
        if (key.AsSpan().SequenceEqual(otherKey)) otherKey[0] ^= 0xFF;

        var otherContent = Bytes(rng, rng.Next(0, 4096));
        if (otherContent.AsSpan().SequenceEqual(content)) otherContent = [.. content, 1];

        var name = ObjectNamer.ComputeHash(content, key);

        // Deterministic and equal for equal content (span and stream paths, separate copies).
        var copy = (byte[])content.Clone();
        var streamed = ObjectNamer.ComputeHashAsync(new MemoryStream(copy), key).GetAwaiter().GetResult();

        return name == ObjectNamer.ComputeHash(content, key)
            && name == ObjectNamer.ComputeHash(copy, key)
            && name == streamed
            && name != ObjectNamer.ComputeHash(content, otherKey)
            && name != ObjectNamer.ComputeHash(otherContent, key);
    }
}
