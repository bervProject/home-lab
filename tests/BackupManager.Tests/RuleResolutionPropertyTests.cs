using BackupManager.Core.Volumes;
using FsCheck;
using FsCheck.Xunit;
namespace BackupManager.Tests;

/// <summary>
/// Feature: local-disk-backup-manager, Property 2: Rule resolution by volume identifier.
/// **Validates: Requirements 1.3, 1.4**
/// </summary>
public class RuleResolutionPropertyTests
{
    private static readonly string[] Segments = ["photos", "2024", "docs", "a b", "x.y", "data", "Z"];

    private static string[] Pick(byte[] picks) =>
        picks.Take(5).Select(p => Segments[p % Segments.Length]).ToArray();

    private static VolumeInfo Vol(string id, string mount) => new(id, "L", mount, true, 100, 50);

    [Property(MaxTest = 200)]
    public bool Roots_ResolveToNewMountPath_ForSameVolumeId(byte[] relPicks, byte oldPick, byte newPick, byte idPick, bool windows, bool upperCaseId)
    {
        var sep = windows ? '\\' : '/';
        var id = "uuid-" + idPick.ToString("x2");
        var segs = Pick(relPicks ?? []);
        var rel = string.Join('/', segs);

        string Mount(byte n) => windows ? $"{(char)('D' + n % 10)}:\\" : $"/mnt/disk{n}";
        var oldMount = Mount(oldPick);
        var newMount = Mount(newPick);

        var binding = new RuleRootBinding(id, rel);
        var other = Vol("other-" + id, "/mnt/other");
        var lookupId = upperCaseId ? id.ToUpperInvariant() : id;

        var resolvedOld = RuleRootResolver.Resolve(binding, [Vol(id, oldMount), other], sep);
        var resolvedNew = RuleRootResolver.Resolve(binding, [other, Vol(lookupId, newMount)], sep);

        var prefix = newMount.TrimEnd('/', '\\');
        var expectedNew = segs.Length == 0 ? newMount : prefix + sep + string.Join(sep, segs);
        var prefixOld = oldMount.TrimEnd('/', '\\');
        var expectedOld = segs.Length == 0 ? oldMount : prefixOld + sep + string.Join(sep, segs);

        var all = RuleRootResolver.ResolveAll([binding], [Vol(lookupId, newMount)], sep);

        return resolvedNew == expectedNew
            && resolvedOld == expectedOld
            && all.Count == 1 && all[0].ResolvedPath == expectedNew
            && RuleRootResolver.Resolve(binding, [other], sep) is null;
    }
}
