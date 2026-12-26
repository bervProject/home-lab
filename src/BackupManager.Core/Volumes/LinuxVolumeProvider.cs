namespace BackupManager.Core.Volumes;

/// <summary>
/// Lists volumes from /proc/self/mountinfo. Roots are injectable so tests can use fixture directories.
/// </summary>
public sealed class LinuxVolumeProvider : IVolumeProvider
{
    private readonly string _mountInfoPath;
    private readonly string _sysRoot;
    private readonly string _devRoot;

    public LinuxVolumeProvider(
        string mountInfoPath = "/proc/self/mountinfo",
        string sysRoot = "/sys",
        string devRoot = "/dev")
    {
        _mountInfoPath = mountInfoPath;
        _sysRoot = sysRoot;
        _devRoot = devRoot;
    }

    public async Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default)
    {
        var content = await File.ReadAllTextAsync(_mountInfoPath, ct);
        var entries = MountInfoParser.ExcludePseudo(MountInfoParser.Parse(content));
        var uuids = LoadUuidMap();
        var volumes = new List<VolumeInfo>();

        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            long total = 0, free = 0;
            try
            {
                var di = new DriveInfo(e.MountPoint);
                total = di.TotalSize;
                free = di.AvailableFreeSpace;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Mount point not accessible: keep the volume listed with unknown capacity.
            }

            var device = ResolveDevice(e.Source);
            var uuid = device is not null && uuids.TryGetValue(device, out var u)
                ? u
                : $"dev:{e.Source}:{e.MajorMinor}";
            var label = Path.GetFileName(e.MountPoint.TrimEnd('/'));
            volumes.Add(new VolumeInfo(
                uuid,
                label.Length > 0 ? label : e.MountPoint,
                e.MountPoint,
                device is not null && IsExternalDevice(device),
                total,
                free));
        }
        return volumes;
    }

    /// <summary>Maps real device paths to filesystem UUIDs using /dev/disk/by-uuid.</summary>
    private Dictionary<string, string> LoadUuidMap()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var dir = Path.Combine(_devRoot, "disk", "by-uuid");
        if (!Directory.Exists(dir)) return map;
        foreach (var link in Directory.EnumerateFileSystemEntries(dir))
        {
            var target = ResolveLink(link);
            if (target is not null) map[target] = Path.GetFileName(link);
        }
        return map;
    }

    private string? ResolveDevice(string source)
    {
        if (!source.StartsWith('/')) return null;
        return ResolveLink(source) ?? source;
    }

    private static string? ResolveLink(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? fi.FullName;
        }
        catch (IOException) { return null; }
    }

    /// <summary>
    /// A device is external when its parent disk reports removable=1 in /sys/block/&lt;disk&gt;/removable
    /// or its sysfs path passes through a USB bus.
    /// </summary>
    private bool IsExternalDevice(string device)
    {
        var name = Path.GetFileName(device);
        var disk = ParentDiskName(name);

        var removable = Path.Combine(_sysRoot, "block", disk, "removable");
        try
        {
            if (File.Exists(removable) && File.ReadAllText(removable).Trim() == "1") return true;

            var classEntry = Path.Combine(_sysRoot, "block", disk);
            var real = ResolveLink(classEntry);
            if (real is not null && real.Contains("/usb", StringComparison.Ordinal)) return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return false;
    }

    /// <summary>sda1 -> sda, nvme0n1p2 -> nvme0n1, mmcblk0p1 -> mmcblk0, sda -> sda.</summary>
    public static string ParentDiskName(string deviceName)
    {
        if (deviceName.StartsWith("nvme") || deviceName.StartsWith("mmcblk") || deviceName.StartsWith("loop"))
        {
            var p = deviceName.LastIndexOf('p');
            if (p > 0 && p < deviceName.Length - 1 && deviceName[(p + 1)..].All(char.IsDigit)
                && char.IsDigit(deviceName[p - 1]))
                return deviceName[..p];
            return deviceName;
        }
        return deviceName.TrimEnd("0123456789".ToCharArray()) is { Length: > 0 } t ? t : deviceName;
    }
}
