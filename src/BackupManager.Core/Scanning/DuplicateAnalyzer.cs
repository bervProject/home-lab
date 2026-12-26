using System.Security.Cryptography;
using BackupManager.Core.Data;

namespace BackupManager.Core.Scanning;

/// <summary>One file inside a <see cref="DuplicateSet"/>.</summary>
public sealed record DuplicateFile(long VolumeId, string RelPath);

/// <summary>Two or more files with identical content. <see cref="ReclaimableBytes"/> is Size * (n - 1).</summary>
public sealed record DuplicateSet(string Sha256, long Size, IReadOnlyList<DuplicateFile> Files)
{
    public long ReclaimableBytes => Size * (Files.Count - 1);
}

public sealed class DuplicateAnalysisRequest
{
    /// <summary>Volumes to analyze, mapped to the absolute path where each is currently mounted.</summary>
    public required IReadOnlyDictionary<long, string> VolumeRoots { get; init; }

    /// <summary>Optional volume-relative prefix (forward slashes) that limits the analysis on every volume. Empty means whole volumes.</summary>
    public string RelPrefix { get; init; } = "";

    /// <summary>When true (default), newly computed full hashes are stored in the file index so later runs skip the read. Local files are never touched.</summary>
    public bool PersistHashes { get; init; } = true;

    public Action<ScanWarning>? OnWarning { get; init; }
}

public sealed class DuplicateAnalysisResult
{
    public IReadOnlyList<DuplicateSet> Sets { get; init; } = [];
    public long TotalReclaimableBytes { get; init; }
    public IReadOnlyList<ScanWarning> Warnings { get; init; } = [];

    /// <summary>Number of files whose full content was read for SHA-256 in this run.</summary>
    public int FullHashReads { get; init; }
}

/// <summary>
/// Finds duplicate files with a staged pipeline so most files are never fully read:
/// 1. group by size, 2. group by the scanner's first-and-last 64 KB hash (<see cref="FileEntry.QuickHash"/>),
/// 3. group by full SHA-256. Files are only opened for reading. The only write is to the file index
/// (the Sha256 column), never to local files.
/// </summary>
public sealed class DuplicateAnalyzer(IScanFileSystem fs, IFileIndexStore store)
{
    private const int BufferSize = 81920;

    public async Task<DuplicateAnalysisResult> AnalyzeAsync(DuplicateAnalysisRequest request, CancellationToken ct = default)
    {
        var warnings = new List<ScanWarning>();
        void Warn(string path, string message)
        {
            var w = new ScanWarning(path, message);
            warnings.Add(w);
            request.OnWarning?.Invoke(w);
        }

        var prefix = request.RelPrefix.Replace('\\', '/').Trim('/');
        var candidates = new List<(long VolumeId, FileEntry Entry)>();
        foreach (var (volumeId, _) in request.VolumeRoots)
        {
            var entries = await store.LoadAsync(volumeId, prefix, ct);
            foreach (var e in entries.Values)
            {
                if (e.IsDeleted) continue;
                if (e.QuickHash is null)
                {
                    Warn(e.RelPath, "File has no quick hash (it could not be read during the scan) and was skipped.");
                    continue;
                }
                candidates.Add((volumeId, e));
            }
        }

        // Stages 1 and 2: size, then quick hash. Singletons cannot be duplicates.
        var survivors = candidates
            .GroupBy(c => c.Entry.Size)
            .Where(g => g.Count() > 1)
            .SelectMany(g => g.GroupBy(c => c.Entry.QuickHash!, StringComparer.Ordinal).Where(q => q.Count() > 1))
            .SelectMany(q => q)
            .ToList();

        // Stage 3: full SHA-256, reusing the stored hash when the index already has one.
        var hashed = new List<(long VolumeId, FileEntry Entry, string Sha)>();
        var newlyHashed = new Dictionary<long, List<FileEntry>>();
        var reads = 0;
        foreach (var (volumeId, entry) in survivors)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Sha256 is not null)
            {
                hashed.Add((volumeId, entry, entry.Sha256));
                continue;
            }

            try
            {
                reads++;
                var abs = Path.Combine(request.VolumeRoots[volumeId], entry.RelPath.Replace('/', Path.DirectorySeparatorChar));
                var (sha, length) = await HashFileAsync(abs, ct);
                if (length != entry.Size)
                {
                    Warn(entry.RelPath, "File changed since the last scan and was skipped. Rescan to refresh the index.");
                    continue;
                }
                hashed.Add((volumeId, entry, sha));
                if (!newlyHashed.TryGetValue(volumeId, out var list)) newlyHashed[volumeId] = list = [];
                list.Add(new FileEntry
                {
                    Id = entry.Id, VolumeId = volumeId, RelPath = entry.RelPath, Size = entry.Size, MTimeUtc = entry.MTimeUtc,
                    QuickHash = entry.QuickHash, Sha256 = sha, LastScannedAt = entry.LastScannedAt, IsDeleted = entry.IsDeleted,
                });
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Warn(entry.RelPath, "File could not be read: " + ex.Message);
            }
        }

        if (request.PersistHashes)
            foreach (var (volumeId, list) in newlyHashed)
                await store.UpsertAsync(volumeId, list, ct);

        var sets = hashed
            .GroupBy(h => (h.Sha, h.Entry.Size))
            .Where(g => g.Count() > 1)
            .Select(g => new DuplicateSet(
                g.Key.Sha,
                g.Key.Size,
                g.Select(h => new DuplicateFile(h.VolumeId, h.Entry.RelPath))
                    .OrderBy(f => f.VolumeId).ThenBy(f => f.RelPath, StringComparer.Ordinal).ToList()))
            .OrderByDescending(s => s.ReclaimableBytes).ThenBy(s => s.Sha256, StringComparer.Ordinal)
            .ToList();

        return new DuplicateAnalysisResult
        {
            Sets = sets,
            TotalReclaimableBytes = sets.Sum(s => s.ReclaimableBytes),
            Warnings = warnings,
            FullHashReads = reads,
        };
    }

    private async Task<(string Sha, long Length)> HashFileAsync(string absPath, CancellationToken ct)
    {
        await using var stream = fs.OpenRead(absPath);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        long total = 0;
        int n;
        while ((n = await stream.ReadAsync(buffer, ct)) > 0)
        {
            sha.AppendData(buffer, 0, n);
            total += n;
        }
        return (Convert.ToHexStringLower(sha.GetHashAndReset()), total);
    }
}
