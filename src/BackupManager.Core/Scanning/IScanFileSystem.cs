namespace BackupManager.Core.Scanning;

/// <summary>One directory child as seen by the scanner. <see cref="Error"/> is set when its metadata could not be read.</summary>
public sealed record FsEntry(string Name, bool IsDirectory, bool IsLink, long Size, DateTime MTimeUtc, string? Error = null);

/// <summary>File system access used by the scanner. Exists so tests can count content reads and inject failures.</summary>
public interface IScanFileSystem
{
    bool DirectoryExists(string path);

    /// <summary>Lists the direct children of a directory. Throws <see cref="UnauthorizedAccessException"/> or <see cref="IOException"/> when the directory cannot be read.</summary>
    IReadOnlyList<FsEntry> ListDirectory(string path);

    /// <summary>Opens a file for reading its content.</summary>
    Stream OpenRead(string path);

    /// <summary>Modification time of a file, or null when it does not exist. The default implementation lists the parent directory.</summary>
    DateTime? GetFileMTimeUtc(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent)) return null;
        var name = Path.GetFileName(path);
        foreach (var e in ListDirectory(parent))
            if (!e.IsDirectory && string.Equals(e.Name, name, StringComparison.Ordinal)) return e.MTimeUtc;
        return null;
    }
}

public sealed class PhysicalScanFileSystem : IScanFileSystem
{
    public bool DirectoryExists(string path) => Directory.Exists(path);

    public IReadOnlyList<FsEntry> ListDirectory(string path)
    {
        var result = new List<FsEntry>();
        foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            try
            {
                // ReparsePoint covers Windows junctions and symlinks, and symlinks on Linux.
                var isLink = info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null;
                var isDir = info.Attributes.HasFlag(FileAttributes.Directory);
                var size = info is FileInfo fi && !isDir ? fi.Length : 0;
                result.Add(new FsEntry(info.Name, isDir, isLink, size, info.LastWriteTimeUtc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.Add(new FsEntry(info.Name, false, false, 0, default, ex.Message));
            }
        }
        return result;
    }

    public DateTime? GetFileMTimeUtc(string path) =>
        File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;

    public Stream OpenRead(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
}
