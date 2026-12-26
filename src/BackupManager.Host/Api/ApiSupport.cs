using Amazon.Runtime;
using BackupManager.Core.Rules;
using BackupManager.Core.Security;
using BackupManager.Core.Storage;
using BackupManager.Core.Volumes;
using BackupManager.Host.Wiring;

namespace BackupManager.Host.Api;

/// <summary>Shared helpers: error shapes, path scope, and exception mapping.</summary>
internal static class ApiSupport
{
    public static IResult Error(int status, string message, string? field = null)
        => Results.Json(new { error = message, field }, statusCode: status);

    public static IResult BadRequest(string message, string? field = null) => Error(StatusCodes.Status400BadRequest, message, field);
    public static IResult NotFound(string message) => Error(StatusCodes.Status404NotFound, message);
    public static IResult Conflict(string message) => Error(StatusCodes.Status409Conflict, message);
    public static IResult Forbidden(string message) => Error(StatusCodes.Status403Forbidden, message);

    /// <summary>Maps the exceptions the endpoints can see from Core and AWS to status codes. Rethrows anything else.</summary>
    public static IResult? MapException(Exception ex) => ex switch
    {
        RuleValidationException v => BadRequest(v.Message, v.Field),
        S3NotConfiguredException n => Conflict(n.Message),
        S3CredentialException c => Conflict(c.Message),
        S3ObjectNotFoundException o => NotFound(o.Message),
        S3TransientException t => Error(StatusCodes.Status502BadGateway, t.Message),
        AmazonServiceException a => Error(StatusCodes.Status502BadGateway, a.Message),
        AmazonClientException a => Conflict(a.Message),
        _ => null,
    };

    /// <summary>
    /// Mounted volumes. Filesystem access is confined to these roots (Requirement 13.8). Backup_Rule roots are always
    /// inside a known Volume, so the volume mounts are the complete set.
    /// </summary>
    public static async Task<IReadOnlyList<VolumeInfo>> MountedAsync(IVolumeProvider volumes, CancellationToken ct)
        => (await volumes.ListVolumesAsync(ct)).Where(v => !string.IsNullOrEmpty(v.MountPath)).ToList();

    /// <summary>Normalizes <paramref name="path"/> and confirms it lies under a mounted volume. Null when it does not.</summary>
    public static string? Confine(string? path, IEnumerable<VolumeInfo> mounted)
        => PathConfinement.TryConfine(path, mounted.Select(v => v.MountPath), out var normalized) ? normalized : null;

    /// <summary>The volume with the longest mount path containing <paramref name="normalizedPath"/>, and the path relative to it.</summary>
    public static (VolumeInfo Volume, string RelPath)? Locate(string normalizedPath, IEnumerable<VolumeInfo> mounted)
    {
        VolumeInfo? best = null;
        string? bestMount = null;
        foreach (var v in mounted)
        {
            var mount = PathConfinement.Normalize(v.MountPath);
            if (mount is null || !PathConfinement.IsConfined(normalizedPath, [mount])) continue;
            if (bestMount is null || mount.Length > bestMount.Length) { best = v; bestMount = mount; }
        }
        if (best is null || bestMount is null) return null;
        var rel = Path.GetRelativePath(bestMount, normalizedPath).Replace('\\', '/');
        return (best, rel == "." ? "" : rel);
    }
}
