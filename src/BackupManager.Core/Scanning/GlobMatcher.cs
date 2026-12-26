using System.Text;
using System.Text.RegularExpressions;

namespace BackupManager.Core.Scanning;

/// <summary>
/// Matches exclude globs against paths relative to the scan root, using forward slashes.
/// A pattern without '/' matches any single path segment (like "node_modules" or "*.tmp").
/// A pattern with '/' matches the whole relative path; a leading '/' is ignored. Wildcards: '*' (no '/'), '**' (any depth), '?'.
/// </summary>
public sealed class GlobMatcher
{
    private readonly List<Regex> _segmentPatterns = [];
    private readonly List<Regex> _pathPatterns = [];

    public GlobMatcher(IEnumerable<string> patterns, bool ignoreCase = false)
    {
        var options = RegexOptions.CultureInvariant | RegexOptions.Compiled | (ignoreCase ? RegexOptions.IgnoreCase : 0);
        foreach (var raw in patterns)
        {
            var pattern = raw.Trim().Replace('\\', '/');
            if (pattern.Length == 0) continue;
            if (pattern.Contains('/'))
                _pathPatterns.Add(new Regex("^" + ToRegex(pattern.TrimStart('/')) + "$", options));
            else
                _segmentPatterns.Add(new Regex("^" + ToRegex(pattern) + "$", options));
        }
    }

    public bool IsEmpty => _segmentPatterns.Count == 0 && _pathPatterns.Count == 0;

    /// <summary>True when the relative path (root-relative, forward slashes) is excluded. For directories, a "dir/**" pattern also excludes the directory itself.</summary>
    public bool IsExcluded(string relativePath, bool isDirectory)
    {
        if (IsEmpty || relativePath.Length == 0) return false;
        var name = relativePath[(relativePath.LastIndexOf('/') + 1)..];
        foreach (var r in _segmentPatterns)
            if (r.IsMatch(name)) return true;
        var candidate = isDirectory ? relativePath + "/" : relativePath;
        foreach (var r in _pathPatterns)
            if (r.IsMatch(relativePath) || r.IsMatch(candidate)) return true;
        return false;
    }

    private static string ToRegex(string glob)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/')
                    {
                        i++;
                        sb.Append("(?:.*/)?");
                    }
                    else sb.Append(".*");
                }
                else sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return sb.ToString();
    }
}
