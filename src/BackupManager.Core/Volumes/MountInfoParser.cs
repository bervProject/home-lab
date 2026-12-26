using System.Text;

namespace BackupManager.Core.Volumes;

/// <summary>One line of /proc/self/mountinfo.</summary>
public sealed record MountEntry(
    string MountId,
    string MajorMinor,
    string Root,
    string MountPoint,
    string FsType,
    string Source);

/// <summary>Pure parsing and filtering of Linux mount tables.</summary>
public static class MountInfoParser
{
    private static readonly HashSet<string> PseudoFilesystems = new(StringComparer.Ordinal)
    {
        "proc", "sysfs", "tmpfs", "devtmpfs", "devpts", "overlay", "cgroup", "cgroup2", "securityfs",
        "debugfs", "tracefs", "configfs", "fusectl", "pstore", "bpf", "mqueue", "hugetlbfs", "autofs",
        "binfmt_misc", "rpc_pipefs", "nsfs", "ramfs", "selinuxfs", "efivarfs", "squashfs", "devfs",
        "fuse.gvfsd-fuse", "fuse.portal", "fuse.lxcfs", "fuse.snapfuse", "binder", "functionfs",
    };

    public static bool IsPseudoFilesystem(string fsType) => PseudoFilesystems.Contains(fsType);

    /// <summary>Parses the whole file. Malformed lines are skipped.</summary>
    public static IReadOnlyList<MountEntry> Parse(string content)
    {
        var result = new List<MountEntry>();
        foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = ParseLine(line.TrimEnd('\r'));
            if (entry is not null) result.Add(entry);
        }
        return result;
    }

    /// <summary>
    /// Format: id parent major:minor root mountpoint options [optional fields...] - fstype source superoptions
    /// </summary>
    public static MountEntry? ParseLine(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sep = Array.IndexOf(parts, "-");
        if (sep < 6 || parts.Length < sep + 3) return null;

        return new MountEntry(
            MountId: parts[0],
            MajorMinor: parts[2],
            Root: Unescape(parts[3]),
            MountPoint: Unescape(parts[4]),
            FsType: parts[sep + 1],
            Source: Unescape(parts[sep + 2]));
    }

    /// <summary>Keeps every entry whose filesystem type is not pseudo.</summary>
    public static IReadOnlyList<MountEntry> ExcludePseudo(IEnumerable<MountEntry> entries) =>
        entries.Where(e => !IsPseudoFilesystem(e.FsType)).ToList();

    /// <summary>Decodes octal escapes such as \040 (space) used in mountinfo paths.</summary>
    internal static string Unescape(string s)
    {
        if (!s.Contains('\\')) return s;
        var input = Encoding.UTF8.GetBytes(s);
        var bytes = new List<byte>(input.Length);
        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] == (byte)'\\' && i + 3 < input.Length
                && IsOctalDigit(input[i + 1]) && IsOctalDigit(input[i + 2]) && IsOctalDigit(input[i + 3]))
            {
                bytes.Add((byte)(((input[i + 1] - '0') << 6) | ((input[i + 2] - '0') << 3) | (input[i + 3] - '0')));
                i += 3;
            }
            else
            {
                bytes.Add(input[i]);
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static bool IsOctalDigit(byte b) => b >= (byte)'0' && b <= (byte)'7';
}
