using Amazon;
using Amazon.S3;
using BackupManager.Core.Encryption;
using BackupManager.Core.Storage;

// backup-manager restore --object <key> --out <path> [--bucket <name>] [--region <region>] [--key-file <path>]
// The Master_Key comes from --key-file or the BACKUP_MANAGER_MASTER_KEY environment variable, never from the
// command line, so it does not show in process listings. AWS credentials use the default SDK chain.
return await RestoreCli.RunAsync(args, Environment.GetEnvironmentVariable, null, Console.Out, Console.Error);

public static class RestoreCli
{
    public const string KeyEnvVar = "BACKUP_MANAGER_MASTER_KEY";
    public const string BucketEnvVar = "BACKUP_MANAGER_BUCKET";

    public static async Task<int> RunAsync(string[] args, Func<string, string?> env, IS3ObjectReader? reader, TextWriter stdout, TextWriter stderr)
    {
        var rest = args.Length > 0 && args[0] == "restore" ? args[1..] : args;
        var opts = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < rest.Length; i++)
        {
            if (rest[i] is "--object" or "--out" or "--bucket" or "--region" or "--key-file" && i + 1 < rest.Length)
                opts[rest[i]] = rest[++i];
            else
            {
                stderr.WriteLine($"restore: unknown or incomplete argument '{rest[i]}'.");
                return Usage(stderr);
            }
        }
        if (!opts.TryGetValue("--object", out var objectKey) || !opts.TryGetValue("--out", out var outPath))
            return Usage(stderr);

        byte[] key;
        try
        {
            var keyText = opts.TryGetValue("--key-file", out var keyFile) ? await File.ReadAllTextAsync(keyFile) : env(KeyEnvVar);
            if (string.IsNullOrWhiteSpace(keyText))
            {
                stderr.WriteLine($"restore: supply the Master_Key with --key-file or the {KeyEnvVar} environment variable.");
                return 2;
            }
            key = MasterKeyService.Parse(keyText);
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"restore: {ex.Message}");
            return 2;
        }

        IDisposable? owned = null;
        if (reader is null)
        {
            var bucket = opts.GetValueOrDefault("--bucket") ?? env(BucketEnvVar);
            if (string.IsNullOrWhiteSpace(bucket))
            {
                stderr.WriteLine($"restore: supply the bucket with --bucket or {BucketEnvVar}.");
                return 2;
            }
            var config = new AmazonS3Config();
            if (opts.TryGetValue("--region", out var region)) config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
            var s3 = new AmazonS3Client(config);
            owned = s3;
            reader = new AwsS3Client(s3, bucket);
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        try
        {
            await new RestoreService(reader).RestoreAsync(objectKey, outPath, key, cts.Token);
            stdout.WriteLine($"Restored '{objectKey}' to '{outPath}'.");
            return 0;
        }
        catch (KeyException)
        {
            stderr.WriteLine("restore failed: the Master_Key is wrong for this object. No file was written.");
            return 3;
        }
        catch (EncryptedDataException ex)
        {
            stderr.WriteLine($"restore failed: {ex.Message} No file was written.");
            return 4;
        }
        catch (S3ObjectNotFoundException ex)
        {
            stderr.WriteLine($"restore failed: {ex.Message}");
            return 5;
        }
        catch (S3CredentialException ex)
        {
            stderr.WriteLine($"restore failed: {ex.Message}");
            return 6;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("restore cancelled. No file was written.");
            return 130;
        }
        catch (Exception ex) when (ex is S3TransientException or IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"restore failed: {ex.Message}");
            return 1;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static int Usage(TextWriter stderr)
    {
        stderr.WriteLine("usage: backup-manager restore --object <key> --out <path> [--bucket <name>] [--region <region>] [--key-file <path>]");
        return 64;
    }
}
