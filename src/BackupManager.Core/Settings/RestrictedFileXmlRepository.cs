using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupManager.Core.Settings;

/// <summary>
/// File-system key ring for Linux. The directory is created with mode 0700 and every key file is
/// restricted to 0600 after it is written (Requirement 8.6). On Windows the keys are encrypted with DPAPI
/// instead, so this wrapper adds nothing there.
/// </summary>
public sealed class RestrictedFileXmlRepository : IXmlRepository
{
    private readonly DirectoryInfo _directory;
    private readonly FileSystemXmlRepository _inner;

    public RestrictedFileXmlRepository(DirectoryInfo directory)
    {
        _directory = directory;
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory.FullName,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(directory.FullName,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            directory.Create();
        }
        _inner = new FileSystemXmlRepository(directory, NullLoggerFactory.Instance);
    }

    public IReadOnlyCollection<XElement> GetAllElements() => _inner.GetAllElements();

    public void StoreElement(XElement element, string friendlyName)
    {
        _inner.StoreElement(element, friendlyName);
        if (OperatingSystem.IsWindows()) return;
        foreach (var file in _directory.EnumerateFiles("*.xml"))
            File.SetUnixFileMode(file.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
