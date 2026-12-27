using BackupManager.Core.Scanning;
using FsCheck.Xunit;

namespace BackupManager.Tests;

public class IgnoreRuleSetCommentsPropertyTests
{
    private static readonly string[] Patterns =
    [
        "*.log", "bin/", "/obj", "node_modules/", "!keep.log", "docs/**/*.md", "**/temp", "a?c", "/src/*.cs",
        "!/src/main.cs", "build", "*", "!*.txt", "x/y", "**/cache/", "\\#hash", "\\!bang"
    ];

    private static readonly string[] Paths =
    [
        "a.log", "keep.log", "bin", "obj", "src/main.cs", "src/util.cs", "node_modules", "docs/a/b.md", "docs/x.md",
        "temp", "deep/er/temp", "abc", "build", "x/y", "a/x/y", "cache", "p/cache", "notes.txt", "#hash", "!bang"
    ];

    private static readonly string[] Fillers =
    [
        "", "   ", "\t", "# comment", "#", "#!not-negation", "# *.log", "#/bin/", "#   indented text"
    ];

    /// <summary>
    /// Feature: scan-ignore-rules, Property 3: Comments and blank lines do not change verdicts.
    /// **Validates: Requirements 2.9**
    /// </summary>
    [Property(MaxTest = 200)]
    public bool Comments_And_Blank_Lines_Do_Not_Change_Verdicts(int seed, bool ignoreCase, bool crlf)
    {
        var rng = new Random(seed);
        var rules = Enumerable.Range(0, rng.Next(0, 9)).Select(_ => Patterns[rng.Next(Patterns.Length)]).ToList();

        var withFillers = new List<string>();
        for (var i = 0; i <= rules.Count; i++)
        {
            for (var k = rng.Next(0, 3); k > 0; k--) withFillers.Add(Fillers[rng.Next(Fillers.Length)]);
            if (i < rules.Count) withFillers.Add(rules[i]);
        }

        var newline = crlf ? "\r\n" : "\n";
        var plain = IgnoreRuleSet.Parse(string.Join(newline, rules), ignoreCase);
        var noisy = IgnoreRuleSet.Parse(string.Join(newline, withFillers), ignoreCase);

        foreach (var path in Paths)
        foreach (var isDir in new[] { false, true })
        {
            if (plain.Evaluate(path, isDir) != noisy.Evaluate(path, isDir)) return false;
        }

        return true;
    }
}
