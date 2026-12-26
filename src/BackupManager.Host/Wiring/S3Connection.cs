using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Amazon.S3;
using BackupManager.Core.Bucket;
using BackupManager.Core.Settings;
using BackupManager.Core.Storage;

namespace BackupManager.Host.Wiring;

/// <summary>Setting keys for the AWS connection and upload limits (Requirement 13.9).</summary>
public static class AwsSettingKeys
{
    public const string Profile = "aws.profile";
    public const string Region = "aws.region";
    public const string Bucket = "aws.bucket";
    public const string BandwidthLimit = "upload.bandwidthLimitBytesPerSecond";
}

/// <summary>Thrown when no bucket or no usable AWS credentials are configured. Not retried by the Job runner.</summary>
public sealed class S3NotConfiguredException(string message) : Exception(message);

/// <summary>
/// Builds the S3 client on first use from the settings (profile, region, bucket) and the default AWS credential chain
/// (environment variables, shared profile). Nothing contacts AWS at startup, so the host runs without credentials.
/// A change to any of the settings makes the next call build a new client.
/// </summary>
public sealed class S3Connection(ISettingsStore settings, IConfiguration configuration) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (string Profile, string Region, string Bucket)? _key;
    private IAmazonS3? _s3;
    private AwsS3Client? _client;

    public sealed record Handle(IAmazonS3 S3, AwsS3Client Client, string Bucket);

    /// <summary>Bucket name from the settings, falling back to the <c>BackupManager:Bucket</c> configuration value. Null when unset.</summary>
    public async Task<string?> GetBucketAsync(CancellationToken ct)
    {
        var bucket = await settings.GetAsync(AwsSettingKeys.Bucket, ct);
        if (string.IsNullOrWhiteSpace(bucket)) bucket = configuration["BackupManager:Bucket"];
        return string.IsNullOrWhiteSpace(bucket) ? null : bucket.Trim();
    }

    public async Task<Handle> GetAsync(CancellationToken ct)
    {
        var bucket = await GetBucketAsync(ct)
            ?? throw new S3NotConfiguredException("No S3 bucket is configured. Set the bucket in Settings.");
        var profile = (await settings.GetAsync(AwsSettingKeys.Profile, ct))?.Trim() ?? "";
        var region = (await settings.GetAsync(AwsSettingKeys.Region, ct))?.Trim() ?? "";
        var key = (profile, region, bucket);

        await _gate.WaitAsync(ct);
        try
        {
            if (_client is null || _s3 is null || _key != key)
            {
                _s3?.Dispose();
                _s3 = CreateClient(profile, region);
                _client = new AwsS3Client(_s3, bucket);
                _key = key;
            }
            return new Handle(_s3, _client, bucket);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static IAmazonS3 CreateClient(string profile, string region)
    {
        try
        {
            var config = new AmazonS3Config();
            if (region.Length > 0) config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);

            if (profile.Length == 0)
                return new AmazonS3Client(config); // default chain: environment variables, then the default profile

            var chain = new CredentialProfileStoreChain();
            if (!chain.TryGetProfile(profile, out var found))
                throw new S3NotConfiguredException($"The AWS profile '{profile}' was not found.");
            if (region.Length == 0 && found.Region is not null) config.RegionEndpoint = found.Region;
            if (!chain.TryGetAWSCredentials(profile, out var credentials))
                throw new S3NotConfiguredException($"The AWS profile '{profile}' has no usable credentials.");
            return new AmazonS3Client(credentials, config);
        }
        catch (S3NotConfiguredException)
        {
            throw;
        }
        catch (Exception ex) when (ex is AmazonClientException or InvalidOperationException or ArgumentException)
        {
            throw new S3NotConfiguredException($"AWS is not configured: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _s3?.Dispose();
        _gate.Dispose();
    }
}

/// <summary>
/// S3 access that resolves the connection on every call. A missing bucket or credentials surfaces as
/// <see cref="S3CredentialException"/>, which the backup Job treats as a failure that is not retried (Requirement 6.9).
/// </summary>
public sealed class ConfiguredS3(S3Connection connection) : IS3Client, IS3ObjectReader, IS3ObjectStore
{
    private async Task<AwsS3Client> ClientAsync(CancellationToken ct)
    {
        try { return (await connection.GetAsync(ct)).Client; }
        catch (S3NotConfiguredException ex) { throw new S3CredentialException(ex.Message, ex); }
    }

    public async Task<string> InitiateMultipartAsync(string key, CancellationToken ct)
        => await (await ClientAsync(ct)).InitiateMultipartAsync(key, ct);

    public async Task<string> UploadPartAsync(string key, string uploadId, int partNumber, Stream data, long length, string sha256Base64, CancellationToken ct)
        => await (await ClientAsync(ct)).UploadPartAsync(key, uploadId, partNumber, data, length, sha256Base64, ct);

    public async Task<string?> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<UploadedPart> parts, CancellationToken ct)
        => await (await ClientAsync(ct)).CompleteMultipartAsync(key, uploadId, parts, ct);

    public async Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct)
        => await (await ClientAsync(ct)).AbortMultipartAsync(key, uploadId, ct);

    public async Task<string?> PutObjectAsync(string key, Stream data, long length, string sha256Base64, CancellationToken ct)
        => await (await ClientAsync(ct)).PutObjectAsync(key, data, length, sha256Base64, ct);

    public async Task<Stream> GetObjectAsync(string key, CancellationToken ct)
        => await (await ClientAsync(ct)).GetObjectAsync(key, ct);

    public async Task<IReadOnlyList<S3ObjectInfo>> ListObjectsAsync(string prefix, CancellationToken ct)
        => await (await ClientAsync(ct)).ListObjectsAsync(prefix, ct);

    public async Task DeleteObjectAsync(string key, CancellationToken ct)
        => await (await ClientAsync(ct)).DeleteObjectAsync(key, ct);
}

/// <summary><see cref="IBucketSetup"/> over the configured bucket. Throws <see cref="S3NotConfiguredException"/> when unset.</summary>
public sealed class ConfiguredBucketSetup(S3Connection connection) : IBucketSetup
{
    private async Task<IBucketSetup> SetupAsync(CancellationToken ct)
    {
        var handle = await connection.GetAsync(ct);
        return new S3BucketSetup(handle.S3, handle.Bucket);
    }

    public async Task ApplyAsync(CancellationToken ct = default) => await (await SetupAsync(ct)).ApplyAsync(ct);

    public async Task<BucketConfiguration> GetLiveConfigurationAsync(CancellationToken ct = default)
        => await (await SetupAsync(ct)).GetLiveConfigurationAsync(ct);

    public async Task<IReadOnlyList<ConfigurationDifference>> CheckAsync(CancellationToken ct = default)
        => await (await SetupAsync(ct)).CheckAsync(ct);
}
