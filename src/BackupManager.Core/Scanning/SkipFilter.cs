namespace BackupManager.Core.Scanning;

/// <summary>
/// Decides whether a child path is skipped by the VCS folder check or by ignore files. Immutable scope chain:
/// each directory adds a scope that holds the rule sets read from its ignore files. Paths are relative to the
/// scan root and use forward slashes.
/// </summary>
public sealed class SkipFilter
{
    public static readonly string[] VcsFolderNames = [".git", ".hg", ".svn"];

    /// <summary>Evaluation order inside one directory. Later files win on conflict.</summary>
    public static readonly string[] IgnoreFileNames = [".dockerignore", ".ignore", ".gitignore"];

    private sealed record Scope(string RelDir, IReadOnlyList<IgnoreRuleSet> RuleSets);

    private readonly bool _skipVcs;
    private readonly bool _respectIgnore;
    private readonly bool _ignoreCase;
    private readonly SkipFilter? _parent;
    private readonly Scope? _scope;

    private SkipFilter(bool skipVcs, bool respectIgnore, bool ignoreCase, SkipFilter? parent, Scope? scope)
    {
        _skipVcs = skipVcs;
        _respectIgnore = respectIgnore;
        _ignoreCase = ignoreCase;
        _parent = parent;
        _scope = scope;
    }

    public static SkipFilter Root(bool skipVcs, bool respectIgnore, bool ignoreCase) =>
        new(skipVcs, respectIgnore, ignoreCase, null, null);

    /// <summary>Child scope for a directory, with the rule sets read from its ignore files (in <see cref="IgnoreFileNames"/> order).</summary>
    public SkipFilter Enter(string relDir, IReadOnlyList<IgnoreRuleSet> ruleSets)
    {
        if (!_respectIgnore || ruleSets.Count == 0) return this;
        return new SkipFilter(_skipVcs, _respectIgnore, _ignoreCase, this,
            new Scope(relDir.Replace('\\', '/').Trim('/'), ruleSets));
    }

    /// <summary>True when the child must be skipped.</summary>
    public bool IsSkipped(string relPath, bool isDirectory)
    {
        var path = relPath.Replace('\\', '/').Trim('/');
        if (path.Length == 0) return false;

        if (_skipVcs && isDirectory)
        {
            var name = path[(path.LastIndexOf('/') + 1)..];
            var cmp = _ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var vcs in VcsFolderNames)
                if (string.Equals(name, vcs, cmp)) return true;
        }

        if (!_respectIgnore) return false;

        var comparison = _ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (var f = this; f != null; f = f._parent)
        {
            if (f._scope is not { } scope) continue;
            string rel;
            if (scope.RelDir.Length == 0) rel = path;
            else if (path.StartsWith(scope.RelDir + "/", comparison)) rel = path[(scope.RelDir.Length + 1)..];
            else continue;

            for (var i = scope.RuleSets.Count - 1; i >= 0; i--)
            {
                var verdict = scope.RuleSets[i].Evaluate(rel, isDirectory);
                if (verdict.HasValue) return verdict.Value;
            }
        }
        return false;
    }
}
