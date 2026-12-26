using BackupManager.Core.Data;
using BackupManager.Core.Scanning;
using FsCheck.Xunit;

namespace BackupManager.Tests;

public class ReclaimableBytesPropertyTests
{
    // Feature: local-disk-backup-manager, Property 7: Reclaimable bytes formula
    private const string Root = "/fake/root";

    /// <summary>**Validates: Requirements 3.5**</summary>
    [Property(MaxTest = 200)]
    public bool ReclaimableBytes_EqualSizeTimesNMinusOne_AndTotalIsSumOverSets(int seed)
    {
        var rng = new Random(seed);
        var fs = new MemoryContentFileSystem();
        var store = new InMemoryFileIndexStore();
        var when = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // Each group is n files with identical content of size s. Groups of one are singletons (not duplicates).
        var expected = new Dictionary<string, (long Size, int Count)>();
        var groupCount = rng.Next(0, 8);
        for (var g = 0; g < groupCount; g++)
        {
            var size = rng.Next(1, 3000);
            var n = rng.Next(1, 7);
            var content = new byte[size];
            rng.NextBytes(content);
            content[0] = (byte)g; // keep groups distinct from each other
            var entries = new Dictionary<long, List<FileEntry>>();
            for (var i = 0; i < n; i++)
            {
                var volume = (long)rng.Next(1, 3);
                var rel = $"g{g}/f{i}.dat";
                fs.Files[Path.Combine(Root + volume, rel.Replace('/', Path.DirectorySeparatorChar))] = content;
                if (!entries.TryGetValue(volume, out var list)) entries[volume] = list = [];
                list.Add(new FileEntry
                {
                    VolumeId = volume, RelPath = rel, Size = size, MTimeUtc = when, QuickHash = "q" + g, LastScannedAt = when,
                });
            }
            foreach (var (volume, list) in entries)
                store.UpsertAsync(volume, list, default).GetAwaiter().GetResult();
            if (n > 1) expected[$"g{g}"] = (size, n);
        }

        var request = new DuplicateAnalysisRequest
        {
            VolumeRoots = new Dictionary<long, string> { [1] = Root + "1", [2] = Root + "2" },
        };
        var result = new DuplicateAnalyzer(fs, store).AnalyzeAsync(request).GetAwaiter().GetResult();

        if (result.Warnings.Count != 0) return false;
        // Contents differ between groups, so every multi-file group is exactly one set.
        var expectedSets = expected.Values.ToList();
        if (result.Sets.Count != expectedSets.Count) return false;

        foreach (var set in result.Sets)
            if (set.ReclaimableBytes != set.Size * (set.Files.Count - 1)) return false;

        var perSetOk = result.Sets.Select(s => (s.Size, s.Files.Count)).OrderBy(x => x)
            .SequenceEqual(expectedSets.Select(e => (e.Size, e.Count)).OrderBy(x => x));
        if (expectedSets.Count == 0) return result.TotalReclaimableBytes == 0 && perSetOk;
        var expectedTotal = expectedSets.Sum(e => e.Size * (e.Count - 1));
        return perSetOk
            && result.TotalReclaimableBytes == result.Sets.Sum(s => s.ReclaimableBytes)
            && result.TotalReclaimableBytes == expectedTotal;
    }

    [Fact]
    public async Task ThreeFilesOfTenBytes_Reclaim20Bytes()
    {
        var fs = new MemoryContentFileSystem();
        var store = new InMemoryFileIndexStore();
        var when = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var content = Enumerable.Range(0, 10).Select(i => (byte)i).ToArray();
        var list = new List<FileEntry>();
        for (var i = 0; i < 3; i++)
        {
            fs.Files[Path.Combine(Root + "1", $"f{i}")] = content;
            list.Add(new FileEntry { VolumeId = 1, RelPath = $"f{i}", Size = 10, MTimeUtc = when, QuickHash = "q", LastScannedAt = when });
        }
        await store.UpsertAsync(1, list, default);

        var result = await new DuplicateAnalyzer(fs, store).AnalyzeAsync(new DuplicateAnalysisRequest
        {
            VolumeRoots = new Dictionary<long, string> { [1] = Root + "1" },
        });

        Assert.Single(result.Sets);
        Assert.Equal(20, result.Sets[0].ReclaimableBytes);
        Assert.Equal(20, result.TotalReclaimableBytes);
    }

    private sealed class MemoryContentFileSystem : IScanFileSystem
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
        public bool DirectoryExists(string path) => true;
        public IReadOnlyList<FsEntry> ListDirectory(string path) => [];
        public Stream OpenRead(string path) => new MemoryStream(Files[path], writable: false);
    }
}
