using BackupManager.Core.Security;
using FsCheck;
using FsCheck.Xunit;

namespace BackupManager.Tests;

public class PasswordHashingPropertyTests
{
    // Low iteration count keeps 100+ runs fast; the algorithm path is identical.
    private const int TestIterations = 1000;

    // Lone surrogates are not valid UTF-16 text and are encoded to U+FFFD, which would make
    // distinct generated strings hash identically. Map them to a valid character.
    private static string Clean(string? s) =>
        new((s ?? string.Empty).Select(c => char.IsSurrogate(c) ? 'x' : c).ToArray());

    /// <summary>
    /// Feature: local-disk-backup-manager, Property 25: Password hashing.
    /// **Validates: Requirements 13.5**
    /// </summary>
    [Property(MaxTest = 100)]
    public bool Hashing_Twice_Differs_And_Verification_Accepts_Only_Original(string? rawPassword, string? rawOther)
    {
        var password = Clean(rawPassword);
        var other = Clean(rawOther);

        var first = PasswordHasher.Hash(password, TestIterations);
        var second = PasswordHasher.Hash(password, TestIterations);

        var differs = first != second;
        var acceptsOriginal = PasswordHasher.Verify(password, first) && PasswordHasher.Verify(password, second);
        var rejectsOther = other == password
            || (!PasswordHasher.Verify(other, first) && !PasswordHasher.Verify(other, second));

        return differs && acceptsOriginal && rejectsOther;
    }
}
