using BackupManager.Core.Data;
using BackupManager.Core.Planning;
using BackupManager.Core.Scanning;
using BackupManager.Core.Storage;
using BackupManager.Core.Volumes;
using Microsoft.EntityFrameworkCore;

namespace BackupManager.Core.Backup;

/// <summary>A rule root with its Volume row and current mount path. <see cref="MountPath"/> is null when the Volume is absent.</summary>
public sealed record RuleRootInfo(long VolumeId, string FsUuid, string RelRoot, string? MountPath)
{
    public bool IsMissing => MountPath is null;
    public string Display => RelRoot.Length == 0 ? FsUuid : $"{FsUuid}/{RelRoot}";
}

public sealed record RuleResolution(BackupRule Rule, IReadOnlyList<RuleRootInfo> Roots)
{
    public IReadOnlyList<string> MissingRoots => Roots.Where(r => r.IsMissing).Select(r => r.Display).ToList();
}

/// <summary>Where a Manifest path comes from locally, and its identity.</summary>
public sealed record LocalSource(string AbsolutePath, long Size, DateTime MTimeUtc, string Sha256, string ContentHash);

public sealed class RuleLocalSnapshot
{
    public required IReadOnlyList<LocalFileState> Files { get; init; }
    public required IReadOnlyList<string> MissingRoots { get; init; }

    /// <summary>Keyed by Manifest path.</summary>
    public required IReadOnlyDictionary<string, LocalSource> Sources { get; init; }
}

/// <summary>
/// Reads the file index of a rule (read-only). Used by dry runs, and by the backup Job after it has scanned and hashed.
/// Only non-deleted files with a full SHA-256 are returned. Includes globs are applied here.
/// </summary>
public sealed class EfLocalIndexReader(
    IDbContextFactory<BackupDbContext> factory,
    IVolumeProvider volumes,
    IFileIndexStore index,
    ContentIdentityProvider identityProvider) : ILocalIndexReader
{
    public async Task<RuleLocalState> GetLocalStateAsync(long ruleId, CancellationToken ct)
    {
        var current = await volumes.ListVolumesAsync(ct).ConfigureAwait(false);
        var resolution = await ResolveAsync(ruleId, current, ct).ConfigureAwait(false);
        if (resolution is null) return new RuleLocalState([], []);
        var identity = await identityProvider.ForRuleAsync(resolution.Rule, ct).ConfigureAwait(false);
        var snapshot = await LoadSnapshotAsync(resolution, identity, ct).ConfigureAwait(false);
        return new RuleLocalState(snapshot.Files, snapshot.MissingRoots);
    }

    public async Task<RuleResolution?> ResolveAsync(long ruleId, IReadOnlyList<VolumeInfo> current, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rule = await db.BackupRules.AsNoTracking()
            .Include(r => r.Roots).ThenInclude(r => r.Volume)
            .FirstOrDefaultAsync(r => r.Id == ruleId, ct).ConfigureAwait(false);
        if (rule is null) return null;

        var roots = rule.Roots
            .OrderBy(r => r.Volume!.FsUuid, StringComparer.Ordinal).ThenBy(r => r.RelRoot, StringComparer.Ordinal)
            .Select(r => new RuleRootInfo(r.VolumeId, r.Volume!.FsUuid, NormalizeRel(r.RelRoot),
                RuleRootResolver.Resolve(new RuleRootBinding(r.Volume.FsUuid, ""), current)))
            .ToList();
        return new RuleResolution(rule, roots);
    }

    public async Task<RuleLocalSnapshot> LoadSnapshotAsync(RuleResolution resolution, ContentIdentity identity, CancellationToken ct)
    {
        var filter = new IncludeFilter(resolution.Rule.Includes);
        var files = new List<LocalFileState>();
        var sources = new Dictionary<string, LocalSource>(StringComparer.Ordinal);

        foreach (var root in resolution.Roots.Where(r => !r.IsMissing))
        {
            var entries = await index.LoadAsync(root.VolumeId, root.RelRoot, ct).ConfigureAwait(false);
            foreach (var e in entries.Values.OrderBy(e => e.RelPath, StringComparer.Ordinal))
            {
                if (e.IsDeleted || e.Sha256 is null || !filter.Matches(root.RelRoot, e.RelPath)) continue;
                var path = Manifest.NormalizePath(BackupPaths.ManifestPath(root.FsUuid, e.RelPath));
                var contentHash = identity.Name(e.Sha256);
                var abs = Path.Combine(root.MountPath!, e.RelPath.Replace('/', Path.DirectorySeparatorChar));
                files.Add(new LocalFileState(path, contentHash));
                sources[path] = new LocalSource(abs, e.Size, e.MTimeUtc, e.Sha256, contentHash);
            }
        }

        return new RuleLocalSnapshot { Files = files, MissingRoots = resolution.MissingRoots, Sources = sources };
    }

    /// <summary>Non-deleted files that were read during the scan but have no full SHA-256 yet.</summary>
    public async Task<IReadOnlyList<(RuleRootInfo Root, FileEntry Entry)>> LoadUnhashedAsync(RuleResolution resolution, CancellationToken ct)
    {
        var filter = new IncludeFilter(resolution.Rule.Includes);
        var result = new List<(RuleRootInfo, FileEntry)>();
        foreach (var root in resolution.Roots.Where(r => !r.IsMissing))
        {
            var entries = await index.LoadAsync(root.VolumeId, root.RelRoot, ct).ConfigureAwait(false);
            foreach (var e in entries.Values.OrderBy(e => e.RelPath, StringComparer.Ordinal))
                if (!e.IsDeleted && e.Sha256 is null && e.QuickHash is not null && filter.Matches(root.RelRoot, e.RelPath))
                    result.Add((root, e));
        }
        return result;
    }

    internal static string NormalizeRel(string rel) => rel.Replace('\\', '/').Trim('/');

    private sealed class IncludeFilter
    {
        private readonly GlobMatcher? _matcher;

        public IncludeFilter(IEnumerable<string> includes)
        {
            var list = includes.Where(i => !string.IsNullOrWhiteSpace(i)).ToList();
            if (list.Count > 0) _matcher = new GlobMatcher(list, OperatingSystem.IsWindows());
        }

        /// <summary>True when there are no includes, or the root-relative path matches one of them.</summary>
        public bool Matches(string relRoot, string volumeRelPath)
        {
            if (_matcher is null) return true;
            var underRoot = relRoot.Length == 0 || volumeRelPath.Length <= relRoot.Length
                ? volumeRelPath
                : volumeRelPath[(relRoot.Length + 1)..];
            return _matcher.IsExcluded(underRoot, isDirectory: false);
        }
    }
}

/// <summary>
/// Remote content set from the ContentObject table, and other rules' references from their latest S3 Manifests.
/// Manifests of deleted rules still count, so their objects are kept (Requirement 4.5). Read-only.
/// </summary>
public sealed class EfRemoteContentReader(
    IDbContextFactory<BackupDbContext> factory,
    IS3ObjectStore objects,
    IS3ObjectReader reader) : IRemoteContentReader
{
    public async Task<IReadOnlyList<RemoteContentState>> ListContentAsync(long ruleId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.ContentObjects.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(r => new RemoteContentState(r.Sha256,
            r.PendingDeleteAt is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null)).ToList();
    }

    public async Task<IReadOnlyCollection<string>> ListOtherReferencedHashesAsync(long ruleId, CancellationToken ct)
    {
        var listed = await objects.ListObjectsAsync(ManifestKeys.Root, ct).ConfigureAwait(false);
        var latest = listed
            .Where(o => ManifestKeys.TryParseRuleId(o.Key, out var id) && id != ruleId)
            .GroupBy(o => { ManifestKeys.TryParseRuleId(o.Key, out var id); return id; })
            .Select(g => g.Select(o => o.Key).OrderByDescending(k => k, StringComparer.Ordinal).First())
            .ToList();

        // A manifest that cannot be read must fail the run: guessing "unreferenced" could delete other rules' content.
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in latest)
        {
            await using var stream = await reader.GetObjectAsync(key, ct).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
            hashes.UnionWith(Manifest.FromUtf8Bytes(buffer.ToArray()).ReferencedHashes());
        }
        return hashes;
    }
}
