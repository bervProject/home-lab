using BackupManager.Core.Data;
using BackupManager.Core.Jobs;
using BackupManager.Core.Scanning;
using BackupManager.Core.Volumes;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Host.Api;

/// <summary>Volumes, folder browsing, scans, and duplicates (Requirements 1.1, 1.6, 2.x, 3.x, 13.8).</summary>
internal static class VolumeEndpoints
{
    private const int MaxListedEntries = 5000;

    public sealed record VolumeDto(string FsUuid, string Label, string MountPath, bool IsExternal, long TotalBytes, long FreeBytes);
    public sealed record MarkExternalRequest(bool IsExternal = true);
    public sealed record FsEntryDto(string Name, string Path, bool IsDirectory, bool IsLink, long? Size, DateTime? ModifiedUtc);
    public sealed record FsListing(string? Path, IReadOnlyList<FsEntryDto> Entries, bool Truncated);
    public sealed record ScanRequestDto(string? Path);
    public sealed record DuplicateFileDto(long VolumeId, string RelPath, string Path);
    public sealed record DuplicateSetDto(string Sha256, long Size, long ReclaimableBytes, IReadOnlyList<DuplicateFileDto> Files);
    public sealed record DuplicatesResponse(IReadOnlyList<DuplicateSetDto> Sets, long TotalReclaimableBytes, int FullHashReads, IReadOnlyList<string> Warnings);

    public static void MapVolumeEndpoints(this RouteGroupBuilder api)
    {
        // Requirement 1.1: label, mount path, total and free bytes.
        api.MapGet("/volumes", async (IVolumeProvider volumes, CancellationToken ct) =>
            Results.Ok((await volumes.ListVolumesAsync(ct)).Select(ToDto)));

        // Requirement 1.6. The id is the volume identifier (FsUuid), not the drive letter.
        api.MapPost("/volumes/{id}/mark-external", async (string id, MarkExternalRequest? body, IVolumeProvider volumes,
            IManualExternalVolumes manual, CancellationToken ct) =>
        {
            var volume = (await volumes.ListVolumesAsync(ct)).FirstOrDefault(v => string.Equals(v.FsUuid, id, StringComparison.OrdinalIgnoreCase));
            if (volume is null) return ApiSupport.NotFound("Volume not found.");
            var flag = body?.IsExternal ?? true;
            await manual.SetAsync(volume.FsUuid, flag, ct);
            return Results.Ok(ToDto((await volumes.ListVolumesAsync(ct)).First(v => v.FsUuid == volume.FsUuid)));
        });

        api.MapGet("/fs", async (string? path, IVolumeProvider volumes, CancellationToken ct) =>
        {
            var mounted = await ApiSupport.MountedAsync(volumes, ct);
            if (string.IsNullOrWhiteSpace(path))
                return Results.Ok(new FsListing(null, mounted.Select(v => new FsEntryDto(
                    string.IsNullOrEmpty(v.Label) ? v.MountPath : v.Label, v.MountPath, true, false, null, null)).ToList(), false));

            var confined = ApiSupport.Confine(path, mounted);
            if (confined is null) return ApiSupport.Forbidden("The path is outside every known volume.");
            return List(confined);
        });

        api.MapPost("/scans", async (ScanRequestDto? body, IVolumeProvider volumes, IJobQueue queue, IDatabaseWriter writer,
            TimeProvider clock, CancellationToken ct) =>
        {
            var current = await volumes.ListVolumesAsync(ct);
            var mounted = current.Where(v => !string.IsNullOrEmpty(v.MountPath)).ToList();

            var targets = new List<(string FsUuid, string RelRoot)>();
            if (string.IsNullOrWhiteSpace(body?.Path))
            {
                targets.AddRange(mounted.Select(v => (v.FsUuid, "")));
            }
            else
            {
                var confined = ApiSupport.Confine(body.Path, mounted);
                if (confined is null) return ApiSupport.Forbidden("The path is outside every known volume.");
                if (!Directory.Exists(confined)) return ApiSupport.BadRequest("The folder does not exist.", "path");
                var located = ApiSupport.Locate(confined, mounted)!.Value;
                targets.Add((located.Volume.FsUuid, located.RelPath));
            }
            if (targets.Count == 0) return ApiSupport.BadRequest("There is no mounted volume to scan.");

            // The scanner keys the file index by Volume row, so make sure the rows exist.
            var rows = await writer.WriteAsync((db, c) => VolumeRegistry.SyncAsync(db, current, clock.GetUtcNow().UtcDateTime, c), ct);
            var ids = new List<long>();
            foreach (var (fsUuid, relRoot) in targets)
            {
                var row = rows.First(r => string.Equals(r.FsUuid, fsUuid, StringComparison.OrdinalIgnoreCase));
                var payload = new ScanJobPayload(row.Id, row.FsUuid, relRoot);
                ids.Add(await queue.EnqueueAsync(JobType.Scan, null, JobTrigger.Manual, ct, payload.ToJson()));
            }
            return Results.Accepted("/api/jobs/" + ids[0], new { jobIds = ids });
        });

        // Requirement 3.5. Runs the staged analysis for the folder a scan covered, or every mounted volume without scanId.
        api.MapGet("/duplicates", async (long? scanId, IVolumeProvider volumes, IDbContextFactory<BackupDbContext> factory,
            IDatabaseWriter writer, TimeProvider clock, DuplicateAnalyzer analyzer, CancellationToken ct) =>
        {
            var current = await volumes.ListVolumesAsync(ct);
            var mounted = current.Where(v => !string.IsNullOrEmpty(v.MountPath)).ToList();
            var roots = new Dictionary<long, string>();
            var relPrefix = "";

            if (scanId is { } id)
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id && j.Type == JobType.Scan, ct);
                if (job is null) return ApiSupport.NotFound("Scan not found.");
                var payload = ScanJobPayload.TryParse(job.Checkpoint);
                if (payload is null) return ApiSupport.BadRequest("The scan has no recorded folder.");
                var volume = mounted.FirstOrDefault(v => string.Equals(v.FsUuid, payload.FsUuid, StringComparison.OrdinalIgnoreCase));
                if (volume is null) return ApiSupport.Conflict("The scanned volume is not mounted.");
                roots[payload.VolumeId] = volume.MountPath;
                relPrefix = payload.RelRoot;
            }
            else
            {
                var rows = await writer.WriteAsync((db, c) => VolumeRegistry.SyncAsync(db, current, clock.GetUtcNow().UtcDateTime, c), ct);
                foreach (var v in mounted)
                    roots[rows.First(r => string.Equals(r.FsUuid, v.FsUuid, StringComparison.OrdinalIgnoreCase)).Id] = v.MountPath;
            }

            var result = await analyzer.AnalyzeAsync(new DuplicateAnalysisRequest { VolumeRoots = roots, RelPrefix = relPrefix }, ct);
            var sets = result.Sets.Select(s => new DuplicateSetDto(s.Sha256, s.Size, s.ReclaimableBytes,
                s.Files.Select(f => new DuplicateFileDto(f.VolumeId, f.RelPath,
                    Path.Combine(roots[f.VolumeId], f.RelPath.Replace('/', Path.DirectorySeparatorChar)))).ToList())).ToList();
            return Results.Ok(new DuplicatesResponse(sets, result.TotalReclaimableBytes, result.FullHashReads,
                result.Warnings.Select(w => $"{w.RelPath}: {w.Message}").ToList()));
        });
    }

    private static VolumeDto ToDto(VolumeInfo v) => new(v.FsUuid, v.Label, v.MountPath, v.IsExternal, v.TotalBytes, v.FreeBytes);

    private static IResult List(string directory)
    {
        try
        {
            var info = new DirectoryInfo(directory);
            if (!info.Exists) return ApiSupport.NotFound("The folder does not exist.");
            // A link inside a volume can point anywhere, so it is never followed.
            if (info.LinkTarget is not null) return ApiSupport.Forbidden("Links are not followed.");

            var entries = new List<FsEntryDto>();
            var truncated = false;
            foreach (var entry in info.EnumerateFileSystemInfos().OrderBy(e => e is not DirectoryInfo).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (entries.Count >= MaxListedEntries) { truncated = true; break; }
                var isDir = entry is DirectoryInfo;
                entries.Add(new FsEntryDto(entry.Name, entry.FullName, isDir, entry.LinkTarget is not null,
                    entry is FileInfo f ? f.Length : null, entry.LastWriteTimeUtc));
            }
            return Results.Ok(new FsListing(info.FullName, entries, truncated));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return ApiSupport.Forbidden("The folder cannot be read.");
        }
        catch (DirectoryNotFoundException)
        {
            return ApiSupport.NotFound("The folder does not exist.");
        }
        catch (IOException ex)
        {
            return ApiSupport.BadRequest(ex.Message);
        }
    }
}
