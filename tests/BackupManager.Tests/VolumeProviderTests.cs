using BackupManager.Core.Volumes;

namespace BackupManager.Tests;

public class VolumeProviderTests
{
    private const string Fixture = """
        22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw,errors=remount-ro
        23 22 0:21 / /proc rw,nosuid,nodev,noexec,relatime shared:12 - proc proc rw
        24 22 0:22 / /sys rw,nosuid shared:2 - sysfs sysfs rw
        25 22 0:23 / /run rw,nosuid - tmpfs tmpfs rw,mode=755
        26 22 0:50 / /var/lib/docker/overlay2/x/merged rw - overlay overlay rw,lowerdir=/a
        40 22 8:17 / /mnt/My\040USB rw,relatime shared:30 - exfat /dev/sdb1 rw
        41 22 259:2 / /data rw,relatime - xfs /dev/nvme0n1p2 rw
        garbage line
        """;

    [Fact]
    public void Parse_ReadsEntriesAndSkipsMalformedLines()
    {
        var entries = MountInfoParser.Parse(Fixture);
        Assert.Equal(7, entries.Count);
        var usb = entries.Single(e => e.FsType == "exfat");
        Assert.Equal("/mnt/My USB", usb.MountPoint);
        Assert.Equal("/dev/sdb1", usb.Source);
    }

    [Fact]
    public void ExcludePseudo_KeepsOnlyRealFilesystems()
    {
        var kept = MountInfoParser.ExcludePseudo(MountInfoParser.Parse(Fixture));
        Assert.Equal(["ext4", "exfat", "xfs"], kept.Select(e => e.FsType));
    }

    [Theory]
    [InlineData("sda1", "sda")]
    [InlineData("sda", "sda")]
    [InlineData("nvme0n1p2", "nvme0n1")]
    [InlineData("nvme0n1", "nvme0n1")]
    [InlineData("mmcblk0p1", "mmcblk0")]
    public void ParentDiskName_MapsPartitionsToDisks(string input, string expected) =>
        Assert.Equal(expected, LinuxVolumeProvider.ParentDiskName(input));

    [Fact]
    public async Task LinuxProvider_ListsNonPseudoVolumesAndFlagsRemovable()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var mountInfo = Path.Combine(root, "mountinfo");
            // Use the temp dir as mount point so DriveInfo can succeed on Linux; on other OSes capacity is 0.
            await File.WriteAllTextAsync(mountInfo,
                $"40 22 8:17 / {root} rw - exfat /dev/sdb1 rw\n25 22 0:23 / /run rw - tmpfs tmpfs rw\n");
            Directory.CreateDirectory(Path.Combine(root, "sys", "block", "sdb"));
            await File.WriteAllTextAsync(Path.Combine(root, "sys", "block", "sdb", "removable"), "1\n");

            var provider = new LinuxVolumeProvider(mountInfo, Path.Combine(root, "sys"), Path.Combine(root, "dev"));
            var volumes = await provider.ListVolumesAsync();

            var v = Assert.Single(volumes);
            Assert.True(v.IsExternal);
            Assert.Equal(root, v.MountPath);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ManualFlag_MarksVolumeExternal()
    {
        var inner = new FakeProvider(new VolumeInfo("ABC", "D", "D:\\", false, 1, 1));
        var manual = new FakeManual(["ABC"]);
        var result = await new ManualExternalFlagVolumeProvider(inner, manual).ListVolumesAsync();
        Assert.True(result.Single().IsExternal);
    }

    private sealed class FakeProvider(params VolumeInfo[] v) : IVolumeProvider
    {
        public Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<VolumeInfo>>(v);
    }

    private sealed class FakeManual(string[] ids) : IManualExternalVolumes
    {
        public Task<IReadOnlySet<string>> GetAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(ids));
        public Task SetAsync(string fsUuid, bool isExternal, CancellationToken ct = default) => Task.CompletedTask;
    }
}
