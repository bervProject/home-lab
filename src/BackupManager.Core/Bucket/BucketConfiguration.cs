namespace BackupManager.Core.Bucket;

/// <summary>The bucket settings the app manages (Requirement 7).</summary>
public sealed record BucketConfiguration
{
    public bool VersioningEnabled { get; init; }

    /// <summary>Days after which STANDARD objects move to STANDARD_IA. Null when no such rule exists.</summary>
    public int? StandardIaTransitionDays { get; init; }

    /// <summary>Number of newest noncurrent versions kept. Null when no such rule exists.</summary>
    public int? NoncurrentVersionsToKeep { get; init; }

    /// <summary>Days after which incomplete multipart uploads are aborted. Null when no such rule exists.</summary>
    public int? AbortIncompleteMultipartDays { get; init; }

    public bool ExpiredDeleteMarkersRemoved { get; init; }

    public bool BlockAllPublicAccess { get; init; }

    public static BucketConfiguration Expected { get; } = new()
    {
        VersioningEnabled = true,
        StandardIaTransitionDays = 30,
        NoncurrentVersionsToKeep = 3,
        AbortIncompleteMultipartDays = 7,
        ExpiredDeleteMarkersRemoved = true,
        BlockAllPublicAccess = true,
    };
}

/// <summary>One setting whose live value differs from the expected value.</summary>
public sealed record ConfigurationDifference(string Setting, string Expected, string Actual);

public static class BucketConfigurationDiff
{
    /// <summary>Pure diff. Returns an empty list when equal, otherwise exactly the settings that differ.</summary>
    public static IReadOnlyList<ConfigurationDifference> Compare(BucketConfiguration expected, BucketConfiguration actual)
    {
        var diffs = new List<ConfigurationDifference>();
        Check(diffs, nameof(BucketConfiguration.VersioningEnabled), expected.VersioningEnabled, actual.VersioningEnabled);
        Check(diffs, nameof(BucketConfiguration.StandardIaTransitionDays), expected.StandardIaTransitionDays, actual.StandardIaTransitionDays);
        Check(diffs, nameof(BucketConfiguration.NoncurrentVersionsToKeep), expected.NoncurrentVersionsToKeep, actual.NoncurrentVersionsToKeep);
        Check(diffs, nameof(BucketConfiguration.AbortIncompleteMultipartDays), expected.AbortIncompleteMultipartDays, actual.AbortIncompleteMultipartDays);
        Check(diffs, nameof(BucketConfiguration.ExpiredDeleteMarkersRemoved), expected.ExpiredDeleteMarkersRemoved, actual.ExpiredDeleteMarkersRemoved);
        Check(diffs, nameof(BucketConfiguration.BlockAllPublicAccess), expected.BlockAllPublicAccess, actual.BlockAllPublicAccess);
        return diffs;
    }

    private static void Check<T>(List<ConfigurationDifference> diffs, string setting, T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            diffs.Add(new ConfigurationDifference(setting, Format(expected), Format(actual)));
    }

    private static string Format<T>(T value) => value?.ToString() ?? "(none)";
}
