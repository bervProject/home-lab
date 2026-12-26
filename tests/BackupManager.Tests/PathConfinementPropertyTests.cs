using BackupManager.Core.Security;
using FsCheck.Xunit;

namespace BackupManager.Tests;

/// <summary>
/// Feature: local-disk-backup-manager, Property 27: Path confinement.
/// **Validates: Requirements 13.8**
/// </summary>
public class PathConfinementPropertyTests
{
    private static readonly string RootA = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "pc-root-a", "data"));
    private static readonly string RootB = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "pc-root-b"));
    private static readonly string[] Roots = [RootA, RootB];

    // Segment vocabulary weighted toward traversal sequences and separators.
    private static readonly string[] Tokens =
        ["a", "bb", "data", "pc-root-a", "pc-root-b", "..", "..", "..", ".", "", "sub dir", "x.y", "DATA"];

    private static readonly string[] Separators = ["/", Path.DirectorySeparatorChar.ToString()];

    private static string Build(string prefix, byte[] picks)
    {
        var sb = new System.Text.StringBuilder(prefix);
        foreach (var p in picks)
        {
            sb.Append(Separators[(p >> 4) % Separators.Length]);
            sb.Append(Tokens[(p & 0x0F) % Tokens.Length]);
        }
        return sb.ToString();
    }

    private static List<string> Components(string path) =>
        path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).ToList();

    /// <summary>Independent reference model: lexically resolve the path and test component-wise prefix.</summary>
    private static bool ModelConfined(string path)
    {
        var cmp = PathConfinement.DefaultComparison;
        var stack = new List<string>();
        foreach (var c in Components(path))
        {
            if (c == ".") continue;
            if (c == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); continue; }
            stack.Add(c);
        }
        foreach (var root in Roots)
        {
            var rc = Components(root);
            if (stack.Count >= rc.Count && rc.Select((c, i) => string.Equals(c, stack[i], cmp)).All(x => x))
                return true;
        }
        return false;
    }

    [Property(MaxTest = 100)]
    public bool Traversal_paths_under_a_root_prefix_match_reference_model(byte[] picks, bool useRootB)
    {
        var path = Build(useRootB ? RootB : RootA, picks ?? []);
        return PathConfinement.IsConfined(path, Roots) == ModelConfined(path);
    }

    [Property(MaxTest = 100)]
    public bool Accepted_paths_are_normalized_and_lie_under_a_root(byte[] picks, bool useRootB)
    {
        var path = Build(useRootB ? RootB : RootA, picks ?? []);
        if (!PathConfinement.TryConfine(path, Roots, out var normalized))
            return normalized.Length == 0;
        var cmp = PathConfinement.DefaultComparison;
        var noDots = !Components(normalized).Any(c => c is "." or "..");
        var under = Roots.Any(r =>
            string.Equals(normalized, r, cmp) ||
            normalized.StartsWith(r + Path.DirectorySeparatorChar, cmp));
        return noDots && under;
    }

    [Property(MaxTest = 100)]
    public bool Arbitrary_strings_are_accepted_only_when_normalized_form_is_under_a_root(string? path)
    {
        if (!PathConfinement.IsConfined(path, Roots))
            return true;
        var normalized = PathConfinement.Normalize(path);
        if (normalized is null) return false;
        var cmp = PathConfinement.DefaultComparison;
        return Roots.Any(r =>
            string.Equals(normalized, r, cmp) ||
            normalized.StartsWith(r + Path.DirectorySeparatorChar, cmp));
    }

    [Property(MaxTest = 100)]
    public bool Escaping_the_root_with_enough_parent_segments_is_rejected(byte extra, byte[] picks)
    {
        // Climb out of RootA (depth + extra levels) then descend into arbitrary names that are not RootB's.
        var depth = Components(RootA).Count + (extra % 4);
        var path = RootA + string.Concat(Enumerable.Repeat("/..", depth)) + "/outside" + Build("", (picks ?? []).Select(p => (byte)(p & 0xF0 | 0)).ToArray());
        return !PathConfinement.IsConfined(path, [RootA]);
    }

    [Property(MaxTest = 100)]
    public bool Sibling_with_shared_name_prefix_is_rejected(byte[] picks)
    {
        var path = Build(RootA + "-evil", picks ?? []);
        return PathConfinement.IsConfined(path, [RootA]) == ModelConfinedSingle(path, RootA);
    }

    private static bool ModelConfinedSingle(string path, string root)
    {
        var cmp = PathConfinement.DefaultComparison;
        var stack = new List<string>();
        foreach (var c in Components(path))
        {
            if (c == ".") continue;
            if (c == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); continue; }
            stack.Add(c);
        }
        var rc = Components(root);
        return stack.Count >= rc.Count && rc.Select((c, i) => string.Equals(c, stack[i], cmp)).All(x => x);
    }

    [Property(MaxTest = 100)]
    public bool Relative_or_empty_paths_are_never_accepted(byte[] picks)
    {
        var rel = "rel" + Build("", picks ?? []);
        return !PathConfinement.IsConfined(rel, Roots) && !PathConfinement.IsConfined("", Roots);
    }
}
