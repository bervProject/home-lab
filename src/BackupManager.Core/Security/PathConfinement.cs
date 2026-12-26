namespace BackupManager.Core.Security;

/// <summary>
/// Pure path confinement: a requested path is accepted only when its normalized form lies
/// under one of the allowed roots (known Volume mount paths and Backup_Rule roots). Requirement 13.8.
/// </summary>
public static class PathConfinement
{
    public static StringComparison DefaultComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <summary>
    /// Returns the normalized absolute path, or null when the input is empty, relative, contains
    /// NUL characters, or uses Windows device/stream syntax. Resolves "." and ".." segments lexically.
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
            return null;
        if (OperatingSystem.IsWindows())
        {
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
                return null;
            // Reject alternate data streams / stray colons (only the drive colon at index 1 is allowed).
            if (path.IndexOf(':', path.Length > 1 && path[1] == ':' ? 2 : 0) >= 0)
                return null;
        }
        if (!Path.IsPathFullyQualified(path))
            return null;
        try
        {
            return TrimTrailingSeparator(Path.GetFullPath(path));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>True when <paramref name="path"/> normalizes to a location equal to or under any root.</summary>
    public static bool IsConfined(string? path, IEnumerable<string> allowedRoots, StringComparison? comparison = null)
        => TryConfine(path, allowedRoots, out _, comparison);

    /// <summary>Normalizes the path and confirms confinement. <paramref name="normalized"/> is set only on success.</summary>
    public static bool TryConfine(string? path, IEnumerable<string> allowedRoots, out string normalized, StringComparison? comparison = null)
    {
        normalized = string.Empty;
        var full = Normalize(path);
        if (full is null)
            return false;
        var cmp = comparison ?? DefaultComparison;
        foreach (var root in allowedRoots)
        {
            var r = Normalize(root);
            if (r is not null && IsUnder(full, r, cmp))
            {
                normalized = full;
                return true;
            }
        }
        return false;
    }

    private static bool IsUnder(string full, string root, StringComparison cmp)
    {
        if (string.Equals(full, root, cmp))
            return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, cmp);
    }

    private static string TrimTrailingSeparator(string full)
    {
        var rootLength = Path.GetPathRoot(full)?.Length ?? 0;
        while (full.Length > rootLength && (full[^1] == Path.DirectorySeparatorChar || full[^1] == Path.AltDirectorySeparatorChar))
            full = full[..^1];
        return full;
    }
}
