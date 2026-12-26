using BackupManager.Core.Security;

namespace BackupManager.Tests;

public class SecurityPolicyTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "bm-root"));

    [Theory]
    [InlineData("sub/file.txt", true)]
    [InlineData("", true)]
    [InlineData("../other/file.txt", false)]
    [InlineData("sub/../../x", false)]
    [InlineData("../bm-root-evil/x", false)]
    public void Confines_relative_to_root(string rel, bool expected)
    {
        var path = Root + Path.DirectorySeparatorChar + rel;
        Assert.Equal(expected, PathConfinement.IsConfined(path, [Root]));
    }

    [Fact]
    public void Rejects_relative_empty_and_nul()
    {
        Assert.False(PathConfinement.IsConfined("a/b", [Root]));
        Assert.False(PathConfinement.IsConfined(null, [Root]));
        Assert.False(PathConfinement.IsConfined(Root + "\0x", [Root]));
        Assert.False(PathConfinement.IsConfined(Root, []));
    }

    [Fact]
    public void Loopback_uses_http_and_lan_requires_enable_and_tls()
    {
        Assert.True(NetworkBindingPolicy.Evaluate("127.0.0.1", false, false).IsAllowed);
        Assert.True(NetworkBindingPolicy.Evaluate("::1", false, false).IsAllowed);
        Assert.False(NetworkBindingPolicy.Evaluate("0.0.0.0", false, true).IsAllowed);
        Assert.False(NetworkBindingPolicy.Evaluate("0.0.0.0", true, false).IsAllowed);
        var ok = NetworkBindingPolicy.Evaluate("192.168.1.5", true, true);
        Assert.True(ok.IsAllowed);
        Assert.True(ok.RequiresTls);
    }
}
