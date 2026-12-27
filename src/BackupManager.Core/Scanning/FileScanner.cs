using System.Security.Cryptography;
using BackupManager.Core.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackupManager.Core.Scanning;

/// <summary>Resume point. Persist it (for example as Job.Checkpoint JSON) and pass it back in <see cref="ScanRequest.Resume"/>.</summary>
/// <param name="ScanStartedUtc">When the scan began. Entries not touched since this time are marked deleted at the end.</param>
/// <param name="LastCompletedDirectory">Volume-relative path (forward slashes) of the last directory whose files were indexed.</param>
public sealed record ScanCheckpoint(DateTime ScanStartedUtc, string LastCompletedDirectory);

public sealed record ScanWarning(string RelPath, string Message);

public sealed class ScanRequest
{
    public required long VolumeId { get; init; }

    /// <summary>Absolute path where the volume is currently mounted.</summary>
    public required string VolumeRootPath { get; init; }

    /// <summary>Scan root relative to the volume root, forward slashes. Empty means the whole volume.</summary>
    public string RelRoot { get; init; } = "";

    /// <summary>Exclude globs, matched against paths relative to the scan root. See <see cref="GlobMatcher"/>.</summary>
    public IReadOnlyList<string> Excludes { get; init; } = [];

    /// <summary>When false (default), symbolic links and junctions are skipped.</summary>
    public bool FollowLinks { get; init; }

    public ScanCheckpoint? Resume { get; init; }

    /// <summary>Called after each directory's entries are persisted.</summary>
    public Func<ScanCheckpoint, CancellationToken, Task>? OnCheckpoint { get; init; }

    public Action<ScanWarning>? OnWarning { get; init; }

    /// <summary>Skip .git, .hg and .svn folders. Default true.</summary>
    public bool SkipVcs { get; init; } = true;

    /// <summary>Apply .dockerignore, .ignore and .gitignore files found during the walk. Default true.</summary>
    public bool RespectIgnoreFiles { get; init; } = true;
}

public sealed class ScanResult
{
    /// <summary>True when the whole tree was walked and removed files were marked deleted.</summary>
    public bool Completed { get; init; }

    /// <summary>True when the scan root does not exist. Nothing is marked deleted (the caller should raise a Safety_Stop).</summary>
    public bool RootMissing { get; init; }

    public ScanCheckpoint? Checkpoint { get; init; }
    public IReadOnlyList<ScanWarning> Warnings { get; init; } = [];
    public int FilesIndexed { get; init; }
    public int FilesHashed { get; init; }

    /// <summary>Number of file content reads this scan performed. Zero for an unchanged tree.</summary>
    public int ContentReads { get; init; }
    public int MarkedDeleted { get; init; }
}

/// <summary>
/// Walks a root and keeps the file index in sync. Order is deterministic: for each directory its files are
/// indexed first, then its subdirectories in ordinal name order. A directory is "completed" once its own files
/// are persisted, and a resumed scan skips every directory up to and including the checkpoint.
/// Files whose size and modification time match the index keep their hashes and are not read.
/// Changed or new files get a QuickHash (first and last 64 KB); their Sha256 is cleared for the duplicate analyzer to fill in.
/// </summary>
public sealed class FileScanner
{
    private readonly IScanFileSystem fs;
    private readonly IFileIndexStore store;
    private readonly TimeProvider clock;

    public FileScanner(IScanFileSystem fs, IFileIndexStore store, TimeProvider clock)
    {
        this.fs = fs;
        this.store = store;
        this.clock = clock;
    }

    public const int QuickHashBytes = 64 * 1024;
    private const int MaxLinkDepth = 64;

    public async Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken ct = default)
    {
        var relRoot = Normalize(request.RelRoot);
        var absRoot = ToAbsolute(request.VolumeRootPath, relRoot);
        if (!fs.DirectoryExists(absRoot))
            return new ScanResult { RootMissing = true };

        var run = new Run(this, request, relRoot, request.Resume?.ScanStartedUtc ?? clock.GetUtcNow().UtcDateTime);
        try
        {
            run.Existing = await store.LoadAsync(request.VolumeId, relRoot, ct);
            await run.WalkAsync(relRoot, 0, run.RootFilter, ct);
        }
        catch (OperationCanceledException)
        {
            run.Interrupted = true;
        }

        var marked = 0;
        if (!run.Interrupted)
            marked = await store.MarkDeletedNotScannedSinceAsync(request.VolumeId, relRoot, run.ScanStarted, ct);

        return new ScanResult
        {
            Completed = !run.Interrupted,
            Checkpoint = run.LastCheckpoint ?? request.Resume,
            Warnings = run.Warnings,
            FilesIndexed = run.FilesIndexed,
            FilesHashed = run.FilesHashed,
            ContentReads = run.ContentReads,
            MarkedDeleted = marked,
        };
    }

    private sealed class Run(FileScanner owner, ScanRequest req, string relRoot, DateTime scanStarted)
    {
        private readonly GlobMatcher _excludes = new(req.Excludes, OperatingSystem.IsWindows());
        public readonly DateTime ScanStarted = scanStarted;
        public readonly SkipFilter RootFilter = SkipFilter.Root(req.SkipVcs, req.RespectIgnoreFiles, OperatingSystem.IsWindows());
        public Dictionary<string, FileEntry> Existing = [];
        public readonly List<ScanWarning> Warnings = [];
        public ScanCheckpoint? LastCheckpoint;
        public bool Interrupted;
        public int FilesIndexed, FilesHashed, ContentReads;

        private IScanFileSystem Fs => owner.fs;

        public async Task WalkAsync(string relDir, int linkDepth, SkipFilter filter, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var resume = req.Resume?.LastCompletedDirectory;
            var cmp = resume is null ? 1 : ComparePreOrder(relDir, resume);
            if (cmp < 0 && !IsAncestor(relDir, resume!)) return; // whole subtree finished before the checkpoint

            IReadOnlyList<FsEntry> children;
            try
            {
                children = Fs.ListDirectory(ToAbsolute(req.VolumeRootPath, relDir));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Warn(relDir, "Directory could not be read: " + ex.Message);
                if (cmp > 0) await PreserveAsync(relDir, ct);
                return;
            }

            if (req.RespectIgnoreFiles)
                filter = filter.Enter(RootRelative(relDir), ReadIgnoreFiles(relDir, children));

            var dirs = new List<FsEntry>();
            var files = new List<FsEntry>();
            foreach (var child in children.OrderBy(c => c.Name, StringComparer.Ordinal))
            {
                if (child.IsLink && !req.FollowLinks) continue;
                var childRel = Join(relDir, child.Name);
                if (_excludes.IsExcluded(RootRelative(childRel), child.IsDirectory)) continue;
                if (filter.IsSkipped(RootRelative(childRel), child.IsDirectory)) continue;
                (child.IsDirectory ? dirs : files).Add(child);
            }

            if (cmp > 0)
            {
                var batch = new List<FileEntry>(files.Count);
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    batch.Add(IndexFile(Join(relDir, file.Name), file));
                }
                await owner.store.UpsertAsync(req.VolumeId, batch, ct);
                FilesIndexed += batch.Count;
                LastCheckpoint = new ScanCheckpoint(ScanStarted, relDir);
                if (req.OnCheckpoint is not null) await req.OnCheckpoint(LastCheckpoint, ct);
            }

            foreach (var dir in dirs)
            {
                var depth = dir.IsLink ? linkDepth + 1 : linkDepth;
                if (depth > MaxLinkDepth)
                {
                    Warn(Join(relDir, dir.Name), "Link depth limit reached; directory skipped.");
                    continue;
                }
                await WalkAsync(Join(relDir, dir.Name), depth, filter, ct);
            }
        }

        /// <summary>Reads the ignore files among the children, once, in <see cref="SkipFilter.IgnoreFileNames"/> order. Unreadable files warn and count as empty.</summary>
        private List<IgnoreRuleSet> ReadIgnoreFiles(string relDir, IReadOnlyList<FsEntry> children)
        {
            var ignoreCase = OperatingSystem.IsWindows();
            var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var result = new List<IgnoreRuleSet>();
            foreach (var name in SkipFilter.IgnoreFileNames)
            {
                var entry = children.FirstOrDefault(c => !c.IsDirectory && (!c.IsLink || req.FollowLinks) && string.Equals(c.Name, name, cmp));
                if (entry is null) continue;
                var rel = Join(relDir, entry.Name);
                try
                {
                    using var stream = Fs.OpenRead(ToAbsolute(req.VolumeRootPath, rel));
                    using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, true);
                    result.Add(IgnoreRuleSet.Parse(reader.ReadToEnd(), ignoreCase));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    Warn(rel, "Ignore file could not be read: " + ex.Message);
                    result.Add(IgnoreRuleSet.Parse("", ignoreCase));
                }
            }
            return result;
        }

        private FileEntry IndexFile(string relPath, FsEntry file)
        {
            Existing.TryGetValue(relPath, out var old);
            var now = owner.clock.GetUtcNow().UtcDateTime;

            if (file.Error is not null)
            {
                Warn(relPath, "File metadata could not be read: " + file.Error);
                if (old is not null)
                {
                    old.LastScannedAt = now;
                    return old; // keep what we know instead of reporting the file as removed
                }
                return new FileEntry { VolumeId = req.VolumeId, RelPath = relPath, LastScannedAt = now };
            }

            var unchanged = old is not null && old.Size == file.Size && old.MTimeUtc == file.MTimeUtc && old.QuickHash is not null;
            if (unchanged)
            {
                old!.LastScannedAt = now;
                old.IsDeleted = false;
                return old;
            }

            var entry = new FileEntry
            {
                Id = old?.Id ?? 0, VolumeId = req.VolumeId, RelPath = relPath,
                Size = file.Size, MTimeUtc = file.MTimeUtc, LastScannedAt = now, IsDeleted = false,
            };
            // Same size and mtime but no quick hash yet (earlier read failed): retry the hash and keep any full hash.
            if (old is not null && old.Size == file.Size && old.MTimeUtc == file.MTimeUtc) entry.Sha256 = old.Sha256;
            try
            {
                ContentReads++;
                entry.QuickHash = ComputeQuickHash(ToAbsolute(req.VolumeRootPath, relPath));
                FilesHashed++;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Warn(relPath, "File could not be read: " + ex.Message);
            }
            return entry;
        }

        private string ComputeQuickHash(string absPath)
        {
            using var stream = Fs.OpenRead(absPath);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[QuickHashBytes];
            var length = stream.Length;
            if (length <= 2L * QuickHashBytes)
            {
                int n;
                while ((n = stream.Read(buffer, 0, buffer.Length)) > 0) sha.AppendData(buffer, 0, n);
            }
            else
            {
                ReadExactly(stream, buffer);
                sha.AppendData(buffer);
                stream.Seek(-QuickHashBytes, SeekOrigin.End);
                ReadExactly(stream, buffer);
                sha.AppendData(buffer);
            }
            return Convert.ToHexStringLower(sha.GetHashAndReset());
        }

        private static void ReadExactly(Stream s, byte[] buffer)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = s.Read(buffer, read, buffer.Length - read);
                if (n == 0) throw new IOException("File shrank while hashing.");
                read += n;
            }
        }

        /// <summary>An unreadable directory keeps its indexed files instead of being treated as emptied.</summary>
        private async Task PreserveAsync(string relDir, CancellationToken ct)
        {
            var now = owner.clock.GetUtcNow().UtcDateTime;
            var kept = new List<FileEntry>();
            foreach (var (path, entry) in Existing)
                if (FileIndexPaths.IsUnder(path, relDir)) { entry.LastScannedAt = now; kept.Add(entry); }
            if (kept.Count > 0) await owner.store.UpsertAsync(req.VolumeId, kept, ct);
        }

        private void Warn(string relPath, string message)
        {
            var w = new ScanWarning(relPath, message);
            Warnings.Add(w);
            req.OnWarning?.Invoke(w);
        }

        private string RootRelative(string relPath) =>
            relRoot.Length == 0 ? relPath
            : relPath.Length <= relRoot.Length ? ""
            : relPath[(relRoot.Length + 1)..];
    }

    // Pre-order position of directories: compare segment by segment (ordinal); an ancestor sorts before its descendants.
    private static int ComparePreOrder(string a, string b)
    {
        var sa = a.Length == 0 ? [] : a.Split('/');
        var sb = b.Length == 0 ? [] : b.Split('/');
        for (var i = 0; i < Math.Min(sa.Length, sb.Length); i++)
        {
            var c = string.CompareOrdinal(sa[i], sb[i]);
            if (c != 0) return c;
        }
        return sa.Length.CompareTo(sb.Length);
    }

    private static bool IsAncestor(string dir, string other) =>
        dir.Length == 0 || other == dir || other.StartsWith(dir + "/", StringComparison.Ordinal);

    private static string Normalize(string rel) => rel.Replace('\\', '/').Trim('/');

    private static string Join(string dir, string name) => dir.Length == 0 ? name : dir + "/" + name;

    private static string ToAbsolute(string volumeRoot, string rel) =>
        rel.Length == 0 ? volumeRoot : Path.Combine(volumeRoot, rel.Replace('/', Path.DirectorySeparatorChar));
}

public static class ScannerServiceCollectionExtensions
{
    /// <summary>Registers the scanner with the physical file system and the EF-backed index. Requires the database services.</summary>
    public static IServiceCollection AddFileScanner(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IScanFileSystem, PhysicalScanFileSystem>();
        services.TryAddSingleton<IFileIndexStore, EfFileIndexStore>();
        services.TryAddSingleton<FileScanner>();
        return services;
    }
}
