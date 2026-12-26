using BackupManager.Core.Planning;
using Xunit;

namespace BackupManager.Tests;

public class ManifestTests
{
    private static readonly string H1 = new('a', 64);
    private static readonly string H2 = new('b', 64);

    [Fact]
    public void Paths_are_stored_with_forward_slashes()
    {
        var m = new Manifest();
        m.Add(@"docs\sub\a.txt", H1);
        m.Add("./photos//b.jpg", H2);

        Assert.Equal(new[] { "docs/sub/a.txt", "photos/b.jpg" }, m.Entries.Keys);
        Assert.Equal(H1, m.Entries["docs/sub/a.txt"]);
    }

    [Fact]
    public void Json_round_trip_is_equal()
    {
        var m = new Manifest(new Dictionary<string, string> { ["x/y.txt"] = H1, ["z.txt"] = H1, ["é/ü.txt"] = H2 });
        var parsed = Manifest.FromJson(m.ToJson());
        Assert.Equal(m, parsed);
        Assert.Equal(m.ToJson(), parsed.ToJson());
    }

    [Fact]
    public void Empty_manifest_round_trips()
    {
        Assert.Equal(new Manifest(), Manifest.FromJson(new Manifest().ToJson()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../x")]
    [InlineData("C:/x")]
    public void Invalid_paths_are_rejected(string path)
    {
        Assert.Throws<ArgumentException>(() => new Manifest().Add(path, H1));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"version\":99,\"entries\":{}}")]
    public void Invalid_json_throws_format_exception(string json)
    {
        Assert.Throws<FormatException>(() => Manifest.FromJson(json));
    }
}
