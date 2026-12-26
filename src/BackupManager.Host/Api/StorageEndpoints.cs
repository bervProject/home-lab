using BackupManager.Core.Bucket;
using BackupManager.Core.Encryption;
using BackupManager.Core.Logging;
using BackupManager.Core.Storage;
using BackupManager.Core.Volumes;
using BackupManager.Host.Wiring;

namespace BackupManager.Host.Api;

/// <summary>Bucket status and setup, and restore (Requirements 7.6, 8.7).</summary>
internal static class StorageEndpoints
{
    public sealed record DifferenceDto(string Setting, string Expected, string Actual);
    public sealed record BucketStatusDto(bool Configured, string? Bucket, BucketConfiguration Expected, BucketConfiguration? Live,
        IReadOnlyList<DifferenceDto> Differences);
    public sealed record RestoreRequest(string ObjectKey, string OutputPath, bool Encrypted = true, string? MasterKey = null);

    public static void MapStorageEndpoints(this RouteGroupBuilder api)
    {
        // Requirement 7.6: the settings that differ from the expected configuration.
        api.MapGet("/bucket/status", async (S3Connection connection, IBucketSetup setup, CancellationToken ct) =>
        {
            var bucket = await connection.GetBucketAsync(ct);
            if (bucket is null)
                return Results.Ok(new BucketStatusDto(false, null, BucketConfiguration.Expected, null, []));
            var live = await setup.GetLiveConfigurationAsync(ct);
            var diffs = BucketConfigurationDiff.Compare(BucketConfiguration.Expected, live);
            return Results.Ok(new BucketStatusDto(true, bucket, BucketConfiguration.Expected, live, Map(diffs)));
        });

        api.MapPost("/bucket/apply-lifecycle", async (S3Connection connection, IBucketSetup setup, CancellationToken ct) =>
        {
            if (await connection.GetBucketAsync(ct) is null) return ApiSupport.Conflict("No S3 bucket is configured.");
            await setup.ApplyAsync(ct);
            return Results.Ok(new { differences = Map(await setup.CheckAsync(ct)) });
        });

        // Requirement 8.7. Writes a new file inside a known volume. Existing files are never overwritten.
        api.MapPost("/restore", async (RestoreRequest? body, IVolumeProvider volumes, RestoreService restore, IS3ObjectReader reader,
            MasterKeyService masterKeys, ISecretRegistry secrets, CancellationToken ct) =>
        {
            if (body is null || string.IsNullOrWhiteSpace(body.ObjectKey)) return ApiSupport.BadRequest("An object key is required.", "objectKey");
            if (string.IsNullOrWhiteSpace(body.OutputPath)) return ApiSupport.BadRequest("An output path is required.", "outputPath");

            var mounted = await ApiSupport.MountedAsync(volumes, ct);
            var output = ApiSupport.Confine(body.OutputPath, mounted);
            if (output is null) return ApiSupport.Forbidden("The output path is outside every known volume.");
            if (File.Exists(output) || Directory.Exists(output)) return ApiSupport.Conflict("The output path already exists.");
            if (!Directory.Exists(Path.GetDirectoryName(output))) return ApiSupport.BadRequest("The output folder does not exist.", "outputPath");

            if (!body.Encrypted)
            {
                await CopyPlainAsync(reader, body.ObjectKey, output, ct);
                return Results.Ok(new { path = output });
            }

            byte[]? key;
            try
            {
                if (!string.IsNullOrWhiteSpace(body.MasterKey)) secrets.Register(body.MasterKey);
                key = string.IsNullOrWhiteSpace(body.MasterKey) ? await masterKeys.GetAsync(ct) : MasterKeyService.Parse(body.MasterKey);
            }
            catch (FormatException ex)
            {
                return ApiSupport.BadRequest(ex.Message, "masterKey");
            }
            if (key is null) return ApiSupport.BadRequest("No Master_Key is stored. Supply the key in the request.", "masterKey");

            try
            {
                await restore.RestoreAsync(body.ObjectKey, output, key, ct);
            }
            catch (KeyException)
            {
                return ApiSupport.BadRequest("The Master_Key does not match this object.", "masterKey");
            }
            catch (EncryptedDataException ex)
            {
                return ApiSupport.BadRequest("The object is not valid encrypted data: " + ex.Message, "objectKey");
            }
            return Results.Ok(new { path = output });
        });
    }

    private static List<DifferenceDto> Map(IEnumerable<ConfigurationDifference> diffs)
        => diffs.Select(d => new DifferenceDto(d.Setting, d.Expected, d.Actual)).ToList();

    /// <summary>Downloads an SSE-encrypted object as is (S3 already decrypted it). Writes a temp file, then moves it into place.</summary>
    private static async Task CopyPlainAsync(IS3ObjectReader reader, string key, string output, CancellationToken ct)
    {
        var temp = output + ".part-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var source = await reader.GetObjectAsync(key, ct))
            await using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await source.CopyToAsync(target, ct);
            File.Move(temp, output);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
