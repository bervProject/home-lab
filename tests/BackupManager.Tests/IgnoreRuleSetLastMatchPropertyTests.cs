using BackupManager.Core.Scanning;
using FsCheck.Xunit;

namespace BackupManager.Tests;

public class IgnoreRuleSetLastMatchPropertyTests
{
    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    // Each catalog entry pairs rule text with an independent predicate describing what it matches.
    private static readonly (string Text, bool Negated, Func<string, bool, bool> Matches)[] Catalog =
    [
        ("*.log", false, (p, d) => Name(p).EndsWith(".log")),
        ("bin/", false, (p, d) => d && Name(p) == "bin"),
        ("/obj", false, (p, d) => p == "obj"),
        ("!keep.log", true, (p, d) => Name(p) == "keep.log"),
        ("build", false, (p, d) => Name(p) == "build"),
        ("x/y", false, (p, d) => p == "x/y"),
        ("*", false, (p, d) => true),
        ("!*.txt", true, (p, d) => Name(p).EndsWith(".txt")),
        ("a?c", false, (p, d) => Name(p).Length == 3 && Name(p)[0] == 'a' && Name(p)[2] == 'c'),
        ("**/temp", false, (p, d) => Name(p) == "temp"),
        ("/src/*.cs", false, (p, d) => p.StartsWith("src/") && !p[4..].Contains('/') && p.EndsWith(".cs")),
        ("!/src/main.cs", true, (p, d) => p == "src/main.cs"),
        ("!bin/", true, (p, d) => d && Name(p) == "bin"),
    ];

    private static readonly string[] Paths =
    [
        "a.log", "keep.log", "bin", "obj", "src/main.cs", "src/util.cs", "docs/a/b.md", "temp", "deep/er/temp",
        "abc", "axc", "build", "x/y", "a/x/y", "notes.txt", "sub/notes.txt", "sub/obj", "other.dat"
    ];

    /// <summary>
    /// Feature: scan-ignore-rules, Property 2: Last matching rule wins.
    /// **Validates: Requirements 2.5, 2.6**
    /// </summary>
    [Property(MaxTest = 200)]
    public bool Last_Matching_Rule_Wins(int seed, bool ignoreCase)
    {
        var rng = new Random(seed);
        var picked = Enumerable.Range(0, rng.Next(0, 11)).Select(_ => Catalog[rng.Next(Catalog.Length)]).ToList();
        var set = IgnoreRuleSet.Parse(string.Join("\n", picked.Select(r => r.Text)), ignoreCase);

        foreach (var path in Paths)
        foreach (var isDir in new[] { false, true })
        {
            bool? expected = null;
            for (var i = picked.Count - 1; i >= 0; i--)
            {
                if (!picked[i].Matches(path, isDir)) continue;
                expected = !picked[i].Negated;
                break;
            }

            if (set.Evaluate(path, isDir) != expected) return false;
        }

        return true;
    }
}
