using BackupManager.Core.Bucket;
using FsCheck.Xunit;

namespace BackupManager.Tests;

public sealed class BucketConfigurationDiffPropertyTests
{
    // Values 0..4 map to a small domain (index 0 = no rule) so that equal settings occur often.
    private static readonly int?[] Domain = [null, 1, 3, 7, 30];

    private static BucketConfiguration Build(bool versioning, byte ia, byte keep, byte abort, bool markers, bool block) => new()
    {
        VersioningEnabled = versioning,
        StandardIaTransitionDays = Domain[ia % Domain.Length],
        NoncurrentVersionsToKeep = Domain[keep % Domain.Length],
        AbortIncompleteMultipartDays = Domain[abort % Domain.Length],
        ExpiredDeleteMarkersRemoved = markers,
        BlockAllPublicAccess = block,
    };

    private static string[] ReferenceDiff(BucketConfiguration e, BucketConfiguration a)
    {
        var names = new List<string>();
        if (e.VersioningEnabled != a.VersioningEnabled) names.Add(nameof(BucketConfiguration.VersioningEnabled));
        if (e.StandardIaTransitionDays != a.StandardIaTransitionDays) names.Add(nameof(BucketConfiguration.StandardIaTransitionDays));
        if (e.NoncurrentVersionsToKeep != a.NoncurrentVersionsToKeep) names.Add(nameof(BucketConfiguration.NoncurrentVersionsToKeep));
        if (e.AbortIncompleteMultipartDays != a.AbortIncompleteMultipartDays) names.Add(nameof(BucketConfiguration.AbortIncompleteMultipartDays));
        if (e.ExpiredDeleteMarkersRemoved != a.ExpiredDeleteMarkersRemoved) names.Add(nameof(BucketConfiguration.ExpiredDeleteMarkersRemoved));
        if (e.BlockAllPublicAccess != a.BlockAllPublicAccess) names.Add(nameof(BucketConfiguration.BlockAllPublicAccess));
        names.Sort(StringComparer.Ordinal);
        return names.ToArray();
    }

    /// <summary>
    /// Feature: local-disk-backup-manager, Property 16: Lifecycle configuration diff.
    /// The diff is empty when configurations are equal, otherwise it lists exactly the settings that differ.
    /// **Validates: Requirements 7.6, 7.7**
    /// </summary>
    [Property(MaxTest = 200)]
    public bool Diff_is_empty_when_equal_and_lists_exactly_the_differing_settings(
        bool v1, byte i1, byte k1, byte a1, bool m1, bool b1,
        bool v2, byte i2, byte k2, byte a2, bool m2, bool b2)
    {
        var expected = Build(v1, i1, k1, a1, m1, b1);
        var actual = Build(v2, i2, k2, a2, m2, b2);

        var diff = BucketConfigurationDiff.Compare(expected, actual);
        var names = diff.Select(d => d.Setting).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        return names.SequenceEqual(ReferenceDiff(expected, actual))
            && (diff.Count == 0) == (expected == actual)
            && names.Distinct().Count() == names.Length
            && BucketConfigurationDiff.Compare(expected, expected).Count == 0;
    }
}
