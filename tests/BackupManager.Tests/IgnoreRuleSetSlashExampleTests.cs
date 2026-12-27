using BackupManager.Core.Scanning;
using Xunit;

namespace BackupManager.Tests;

/// <summary>Examples for trailing and leading slash rules. Validates: Requirements 2.7, 2.8.</summary>
public class IgnoreRuleSetSlashExampleTests
{
    private static IgnoreRuleSet Parse(string text) => IgnoreRuleSet.Parse(text, ignoreCase: false);

    [Fact]
    public void Trailing_Slash_Matches_Directory()
    {
        var rules = Parse("build/");
        Assert.True(rules.Evaluate("build", isDirectory: true));
        Assert.True(rules.Evaluate("a/b/build", isDirectory: true));
    }

    [Fact]
    public void Trailing_Slash_Does_Not_Match_File()
    {
        var rules = Parse("build/");
        Assert.Null(rules.Evaluate("build", isDirectory: false));
        Assert.Null(rules.Evaluate("a/build", isDirectory: false));
    }

    [Fact]
    public void Rule_Without_Trailing_Slash_Matches_File_And_Directory()
    {
        var rules = Parse("build");
        Assert.True(rules.Evaluate("build", isDirectory: false));
        Assert.True(rules.Evaluate("build", isDirectory: true));
    }

    [Fact]
    public void Leading_Slash_Matches_Only_At_Top_Level()
    {
        var rules = Parse("/obj");
        Assert.True(rules.Evaluate("obj", isDirectory: true));
        Assert.True(rules.Evaluate("obj", isDirectory: false));
        Assert.Null(rules.Evaluate("src/obj", isDirectory: true));
        Assert.Null(rules.Evaluate("a/b/obj", isDirectory: false));
    }

    [Fact]
    public void Leading_Slash_With_Glob_Is_Anchored()
    {
        var rules = Parse("/*.log");
        Assert.True(rules.Evaluate("a.log", isDirectory: false));
        Assert.Null(rules.Evaluate("sub/a.log", isDirectory: false));
    }

    [Fact]
    public void Leading_And_Trailing_Slash_Combine()
    {
        var rules = Parse("/dist/");
        Assert.True(rules.Evaluate("dist", isDirectory: true));
        Assert.Null(rules.Evaluate("dist", isDirectory: false));
        Assert.Null(rules.Evaluate("pkg/dist", isDirectory: true));
    }

    [Fact]
    public void Negated_Directory_Only_Rule_Reincludes_Directory()
    {
        var rules = Parse("*\n!keep/");
        Assert.False(rules.Evaluate("keep", isDirectory: true));
        Assert.True(rules.Evaluate("keep", isDirectory: false));
    }
}
