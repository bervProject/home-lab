using BackupManager.Core.Volumes;
using FsCheck.Xunit;

namespace BackupManager.Tests;

public class PseudoFilesystemExclusionPropertyTests
{
    // Feature: local-disk-backup-manager, Property 1: Pseudo filesystems are never listed
    private static readonly string[] Pseudo =
    {
        "proc", "sysfs", "tmpfs", "devtmpfs", "devpts", "overlay", "cgroup", "cgroup2", "securityfs",
        "debugfs", "tracefs", "configfs", "fusectl", "pstore", "bpf", "mqueue", "hugetlbfs", "autofs",
        "binfmt_misc", "rpc_pipefs", "nsfs", "ramfs", "selinuxfs", "efivarfs", "squashfs", "devfs",
        "fuse.gvfsd-fuse", "fuse.portal", "fuse.lxcfs", "fuse.snapfuse", "binder", "functionfs",
    };

    private static readonly string[] Real =
    {
        "ext4", "ext3", "xfs", "btrfs", "ntfs", "ntfs3", "vfat", "exfat", "f2fs", "zfs", "nfs4", "cifs",
        "fuse.sshfs", "fuse.ntfs-3g", "fuse.exfat", "iso9660", "udf", "reiserfs", "jfs", "hfsplus",
    };

    private static readonly string[] All = Pseudo.Concat(Real).ToArray();

    private static List<MountEntry> BuildTable(int[] codes) =>
        codes.Select((code, i) =>
        {
            var fs = All[(int)((uint)code % (uint)All.Length)];
            return new MountEntry(
                MountId: i.ToString(),
                MajorMinor: $"8:{i}",
                Root: "/",
                MountPoint: $"/mnt/m{i}",
                FsType: fs,
                Source: $"/dev/src{i}");
        }).ToList();

    /// <summary>**Validates: Requirements 1.2**</summary>
    [Property(MaxTest = 200)]
    public bool ExcludePseudo_RemovesAllPseudoAndKeepsEverythingElse(int[] codes)
    {
        var table = BuildTable(codes ?? Array.Empty<int>());

        var result = MountInfoParser.ExcludePseudo(table);

        var noPseudo = result.All(e => !Pseudo.Contains(e.FsType));
        var expected = table.Where(e => !Pseudo.Contains(e.FsType)).ToList();
        var keepsAllOthers = result.SequenceEqual(expected);

        return noPseudo && keepsAllOthers;
    }
}
