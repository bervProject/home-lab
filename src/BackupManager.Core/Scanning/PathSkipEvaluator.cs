using System.Collections.Concurrent;

namespace BackupManager.Core.Scanning;

/// <summary>
/// Decides whether a Watcher event path should start a Job, using the same <see cref="SkipFilter"/> as the Scanner.
/// Ignore files are cached by path and modification time. Created per watched root.
/// </summary>
public sealed class PathSkipEvaluator
{
    private readonly string _root;
    private readonly bool _skipVcs;
    private readonly bool _respectIgnore;
    private readonly bool _ignoreCase;
    private readonly IScanFileSystem _fs;
    private readonly ConcurrentDictionary<string, (DateTime MTime, IgnoreRuleSet Rules)> _cache = new();

    public PathSkipEvaluator(string root, bool skipVcs, bool respectIgnore, IScanFileSystem? fs = null, bool? ignoreCase = null)
    {
        _root = Path.GetFullPath(root);
        _skipVcs = skipVcs;
        _respectIgnore = respectIgnore;
        _fs = fs ?? new PhysicalScanFileSystem();
        _ignoreCase = ignoreCase ?? OperatingSystem.IsWindows();
    }

    /// <summary>
    /// True when a change at <paramref name="eventPath"/> should notify. An empty path always notifies. A path the
    /// Scanner would skip does not notify, unless an ignore file on the way could not be read (it counts as empty and notifies).
    /// A change to an Ignore_File notifies unless that file is itself skipped.
    /// </summary>
    public bool ShouldNotify(string eventPath)
    {
        if (string.IsNullOrEmpty(eventPath)) return true;
        if (!_skipVcs && !_respectIgnore) return true;

        string rel;
        try { rel = Path.GetRelativePath(_root, Path.GetFullPath(eventPath)); }
        catch (ArgumentException) { return true; }
        if (rel == "." || rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(rel)) return true;

        var parts = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var filter = SkipFilter.Root(_skipVcs, _respectIgnore, _ignoreCase);
        var dir = _root;
        var relDir = "";
        var readFailed = false;

        for (var i = 0; i < parts.Length; i++)
        {
            if (_respectIgnore) filter = filter.Enter(relDir, ReadIgnoreFiles(dir, ref readFailed));

            var childPath = Path.Combine(dir, parts[i]);
            var relPath = relDir.Length == 0 ? parts[i] : relDir + "/" + parts[i];
            var isDirectory = i < parts.Length - 1 || SafeDirectoryExists(childPath);
            if (filter.IsSkipped(relPath, isDirectory)) return readFailed;

            dir = childPath;
            relDir = relPath;
        }
        return true;
    }

    private bool SafeDirectoryExists(string path)
    {
        try { return _fs.DirectoryExists(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private List<IgnoreRuleSet> ReadIgnoreFiles(string dir, ref bool failed)
    {
        var result = new List<IgnoreRuleSet>();
        foreach (var name in SkipFilter.IgnoreFileNames)
        {
            var path = Path.Combine(dir, name);
            try
            {
                var mtime = _fs.GetFileMTimeUtc(path);
                if (mtime is null) { _cache.TryRemove(path, out _); continue; }
                if (_cache.TryGetValue(path, out var hit) && hit.MTime == mtime.Value)
                {
                    result.Add(hit.Rules);
                    continue;
                }
                using var stream = _fs.OpenRead(path);
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, true);
                var rules = IgnoreRuleSet.Parse(reader.ReadToEnd(), _ignoreCase);
                _cache[path] = (mtime.Value, rules);
                result.Add(rules);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed = true;
                result.Add(IgnoreRuleSet.Parse("", _ignoreCase));
            }
        }
        return result;
    }
}
