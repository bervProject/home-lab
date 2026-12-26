using Amazon.S3;
using Amazon.S3.Model;

namespace BackupManager.Core.Bucket;

public interface IBucketSetup
{
    /// <summary>Applies versioning, lifecycle rules, and the public access block.</summary>
    Task ApplyAsync(CancellationToken ct = default);

    /// <summary>Reads the live bucket configuration.</summary>
    Task<BucketConfiguration> GetLiveConfigurationAsync(CancellationToken ct = default);

    /// <summary>Returns the settings whose live value differs from the expected configuration.</summary>
    Task<IReadOnlyList<ConfigurationDifference>> CheckAsync(CancellationToken ct = default);
}

public sealed class S3BucketSetup(IAmazonS3 s3, string bucketName) : IBucketSetup
{
    public const string TransitionRuleId = "backup-manager-transition-standard-ia";
    public const string NoncurrentRuleId = "backup-manager-noncurrent-versions";
    public const string MultipartRuleId = "backup-manager-abort-multipart";
    private static readonly string[] ManagedRuleIds = [TransitionRuleId, NoncurrentRuleId, MultipartRuleId];

    public async Task ApplyAsync(CancellationToken ct = default)
    {
        var expected = BucketConfiguration.Expected;

        await s3.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = bucketName,
            VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
        }, ct);

        // PutLifecycleConfiguration replaces the whole set, so keep rules this app does not own.
        var rules = (await GetLifecycleRulesAsync(ct)).Where(r => !ManagedRuleIds.Contains(r.Id)).ToList();
        rules.AddRange(BuildManagedRules(expected));
        await s3.PutLifecycleConfigurationAsync(new PutLifecycleConfigurationRequest
        {
            BucketName = bucketName,
            Configuration = new LifecycleConfiguration { Rules = rules },
        }, ct);

        await s3.PutPublicAccessBlockAsync(new PutPublicAccessBlockRequest
        {
            BucketName = bucketName,
            PublicAccessBlockConfiguration = new PublicAccessBlockConfiguration
            {
                BlockPublicAcls = true,
                IgnorePublicAcls = true,
                BlockPublicPolicy = true,
                RestrictPublicBuckets = true,
            },
        }, ct);
    }

    public async Task<BucketConfiguration> GetLiveConfigurationAsync(CancellationToken ct = default)
    {
        var versioning = await s3.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = bucketName }, ct);
        var rules = (await GetLifecycleRulesAsync(ct)).Where(r => r.Status == LifecycleRuleStatus.Enabled).ToList();

        var transition = rules.SelectMany(r => r.Transitions ?? [])
            .FirstOrDefault(t => t.StorageClass == S3StorageClass.StandardInfrequentAccess);
        var keep = rules.Select(r => r.NoncurrentVersionExpiration?.NewerNoncurrentVersions)
            .FirstOrDefault(v => v is not null);
        var abort = rules.Select(r => r.AbortIncompleteMultipartUpload?.DaysAfterInitiation)
            .FirstOrDefault(v => v is not null);

        return new BucketConfiguration
        {
            VersioningEnabled = versioning.VersioningConfig?.Status == VersionStatus.Enabled,
            StandardIaTransitionDays = transition?.Days,
            NoncurrentVersionsToKeep = keep,
            AbortIncompleteMultipartDays = abort,
            ExpiredDeleteMarkersRemoved = rules.Any(r => r.Expiration?.ExpiredObjectDeleteMarker == true),
            BlockAllPublicAccess = await GetBlockAllPublicAccessAsync(ct),
        };
    }

    public async Task<IReadOnlyList<ConfigurationDifference>> CheckAsync(CancellationToken ct = default) =>
        BucketConfigurationDiff.Compare(BucketConfiguration.Expected, await GetLiveConfigurationAsync(ct));

    internal static List<LifecycleRule> BuildManagedRules(BucketConfiguration c)
    {
        var rules = new List<LifecycleRule>();
        if (c.StandardIaTransitionDays is { } days)
            rules.Add(new LifecycleRule
            {
                Id = TransitionRuleId,
                Status = LifecycleRuleStatus.Enabled,
                Filter = AllObjects(),
                Transitions = [new LifecycleTransition { Days = days, StorageClass = S3StorageClass.StandardInfrequentAccess }],
            });

        if (c.NoncurrentVersionsToKeep is { } keep)
            rules.Add(new LifecycleRule
            {
                Id = NoncurrentRuleId,
                Status = LifecycleRuleStatus.Enabled,
                Filter = AllObjects(),
                // S3 requires NoncurrentDays; with NewerNoncurrentVersions it applies only beyond the newest N.
                NoncurrentVersionExpiration = new LifecycleRuleNoncurrentVersionExpiration { NoncurrentDays = 1, NewerNoncurrentVersions = keep },
                Expiration = c.ExpiredDeleteMarkersRemoved ? new LifecycleRuleExpiration { ExpiredObjectDeleteMarker = true } : null,
            });

        if (c.AbortIncompleteMultipartDays is { } abortDays)
            rules.Add(new LifecycleRule
            {
                Id = MultipartRuleId,
                Status = LifecycleRuleStatus.Enabled,
                Filter = AllObjects(),
                AbortIncompleteMultipartUpload = new LifecycleRuleAbortIncompleteMultipartUpload { DaysAfterInitiation = abortDays },
            });
        return rules;
    }

    private static LifecycleFilter AllObjects() =>
        new() { LifecycleFilterPredicate = new LifecyclePrefixPredicate { Prefix = "" } };

    private async Task<List<LifecycleRule>> GetLifecycleRulesAsync(CancellationToken ct)
    {
        try
        {
            var response = await s3.GetLifecycleConfigurationAsync(bucketName, ct);
            return response.Configuration?.Rules ?? [];
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode == "NoSuchLifecycleConfiguration")
        {
            return [];
        }
    }

    private async Task<bool> GetBlockAllPublicAccessAsync(CancellationToken ct)
    {
        try
        {
            var response = await s3.GetPublicAccessBlockAsync(new GetPublicAccessBlockRequest { BucketName = bucketName }, ct);
            var p = response.PublicAccessBlockConfiguration;
            return p is { BlockPublicAcls: true, IgnorePublicAcls: true, BlockPublicPolicy: true, RestrictPublicBuckets: true };
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "NoSuchPublicAccessBlockConfiguration" or "NotImplemented")
        {
            // NotImplemented: S3-compatible stores such as MinIO lack the API, so public access is not blocked by it.
            return false;
        }
    }
}
