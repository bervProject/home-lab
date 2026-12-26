namespace BackupManager.Core.Volumes;

/// <summary>A volume as discovered on the current machine. <see cref="FsUuid"/> is the stable identity.</summary>
public sealed record VolumeInfo(
    string FsUuid,
    string Label,
    string MountPath,
    bool IsExternal,
    long TotalBytes,
    long FreeBytes);

public interface IVolumeProvider
{
    Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default);
}

/// <summary>Persists the set of volume identifiers the user marked as external.</summary>
public interface IManualExternalVolumes
{
    Task<IReadOnlySet<string>> GetAsync(CancellationToken ct = default);
    Task SetAsync(string fsUuid, bool isExternal, CancellationToken ct = default);
}
