using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace BackupManager.Core.Volumes;

/// <summary>
/// Lists volumes with DriveInfo. USB disks are flagged through WMI Win32_DiskDrive (InterfaceType USB),
/// mapped to drive letters via Win32_DiskDriveToDiskPartition and Win32_LogicalDiskToPartition.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsVolumeProvider : IVolumeProvider
{
    public Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default)
    {
        var usbLetters = GetUsbDriveLetters();
        var volumes = new List<VolumeInfo>();

        foreach (var drive in DriveInfo.GetDrives())
        {
            ct.ThrowIfCancellationRequested();
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
            if (!drive.IsReady) continue;

            var root = drive.Name; // "E:\"
            var letter = root.TrimEnd('\\').ToUpperInvariant();
            var serial = GetVolumeSerial(root);
            var id = serial is not null ? $"{serial:X8}" : $"drive:{letter}";
            var external = drive.DriveType == DriveType.Removable || usbLetters.Contains(letter);

            volumes.Add(new VolumeInfo(id, drive.VolumeLabel, root, external, drive.TotalSize, drive.AvailableFreeSpace));
        }
        return Task.FromResult<IReadOnlyList<VolumeInfo>>(volumes);
    }

    private static HashSet<string> GetUsbDriveLetters()
    {
        var letters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var disks = new System.Management.ManagementObjectSearcher(
                "SELECT DeviceID, InterfaceType, PNPDeviceID FROM Win32_DiskDrive");
            foreach (System.Management.ManagementObject disk in disks.Get())
            {
                var iface = disk["InterfaceType"] as string;
                var pnp = disk["PNPDeviceID"] as string;
                var isUsb = string.Equals(iface, "USB", StringComparison.OrdinalIgnoreCase)
                    || (pnp?.StartsWith("USBSTOR", StringComparison.OrdinalIgnoreCase) ?? false);
                if (!isUsb) continue;

                var diskId = Escape((string)disk["DeviceID"]);
                using var parts = new System.Management.ManagementObjectSearcher(
                    $"ASSOCIATORS OF {{Win32_DiskDrive.DeviceID='{diskId}'}} WHERE AssocClass = Win32_DiskDriveToDiskPartition");
                foreach (System.Management.ManagementObject part in parts.Get())
                {
                    var partId = Escape((string)part["DeviceID"]);
                    using var logical = new System.Management.ManagementObjectSearcher(
                        $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partId}'}} WHERE AssocClass = Win32_LogicalDiskToPartition");
                    foreach (System.Management.ManagementObject ld in logical.Get())
                        if (ld["DeviceID"] is string letter) letters.Add(letter);
                }
            }
        }
        catch (Exception ex) when (ex is System.Management.ManagementException or COMException or UnauthorizedAccessException)
        {
            // WMI unavailable: fall back to DriveType and the manual external flag.
        }
        return letters;
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("'", "\\'");

    private static uint? GetVolumeSerial(string root) =>
        GetVolumeInformationW(root, null, 0, out var serial, out _, out _, null, 0) ? serial : null;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(
        string rootPathName, StringBuilder? volumeNameBuffer, int volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags,
        StringBuilder? fileSystemNameBuffer, int fileSystemNameSize);
}
