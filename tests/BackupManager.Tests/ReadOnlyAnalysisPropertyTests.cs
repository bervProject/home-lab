using System.Security.Cryptography;
using BackupManager.Core.Scanning;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public class ReadOnlyAnalysisPropertyTests
{
    // Feature: local-disk-backup-manager, Property 8: Duplicate analysis does not change local files
    private static readonly string[] DirNames = ["a", "b", "c"];

    public sealed record Tree(IReadOnlyList<(string Path, byte[] Content)> Files);

    private static Tree BuildTree(int seed)
    {
        var rng = new Random(seed);
        var files = new List<(string, byte[])>();
        var count = rng.Next(0, 16);
        for (var i = 0; i < count; i++)
        {
            var dirs = Enumerable.Range(0, rng.Next(0, 3)).Select(_ => DirNames[rng.Next(DirNames.Length)]);
            files.Add((string.Join('/', dirs.Append($"f{i}.dat")), ContentFor(rng.Next(0, 5), rng.Next(0, 4))));
        }
        return new Tree(files);
    }

    private static byte[] ContentFor(int pool, int extra)
    {
        // Small pool forces duplicates; 'extra' makes same-size files with different content.
        var bytes = new byte[pool * 700];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(pool * 31 + extra * 7 + (i % 5 == 0 ? extra : 0));
        return bytes;
    }

    /// <summary>**Validates: Requirements 3.6**</summary>
    [Property(MaxTest = 100)]
    public bool AnalysisLeavesTreeUnchanged_AndInvokesNoWriteOperations(int seed) => Check(BuildTree(seed));

    private static bool Check(Tree tree)
    {
        var root = Path.Combine(Path.GetTempPath(), "bm-ro-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var baseTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var n = 0;
            foreach (var (path, content) in tree.Files)
            {
                var abs = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                File.WriteAllBytes(abs, content);
                File.SetLastWriteTimeUtc(abs, baseTime.AddSeconds(n++ * 17));
            }

            var recording = new RecordingFileSystem(new PhysicalScanFileSystem());
            var store = new InMemoryFileIndexStore();
            var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var scan = new FileScanner(recording, store, clock)
                .ScanAsync(new ScanRequest { VolumeId = 1, VolumeRootPath = root }).GetAwaiter().GetResult();
            if (!scan.Completed) return false;

            var before = Snapshot(root);
            recording.Calls.Clear();

            var analyzer = new DuplicateAnalyzer(recording, store);
            analyzer.AnalyzeAsync(new DuplicateAnalysisRequest
            {
                VolumeRoots = new Dictionary<long, string> { [1] = root },
            }).GetAwaiter().GetResult();

            var after = Snapshot(root);
            var onlyReads = recording.Calls.All(c => c is "OpenRead" or "ListDirectory" or "DirectoryExists")
                && recording.WriteAttempts == 0;
            return before.SequenceEqual(after) && onlyReads;
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    /// <summary>Directories and files with content hash, size, mtime, and attributes, sorted by path.</summary>
    private static List<string> Snapshot(string root) =>
        new DirectoryInfo(root).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
            .OrderBy(i => i.FullName, StringComparer.Ordinal)
            .Select(i => i is FileInfo f
                ? $"F|{Path.GetRelativePath(root, f.FullName)}|{f.Length}|{f.LastWriteTimeUtc.Ticks}|{f.Attributes}|{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.FullName)))}"
                : $"D|{Path.GetRelativePath(root, i.FullName)}|{i.Attributes}")
            .ToList();

    /// <summary>Wraps a file system, records each call, and returns read-only streams so any write attempt fails and is counted.</summary>
    private sealed class RecordingFileSystem(IScanFileSystem inner) : IScanFileSystem
    {
        public readonly List<string> Calls = [];
        public int WriteAttempts;

        public bool DirectoryExists(string path) { Calls.Add("DirectoryExists"); return inner.DirectoryExists(path); }
        public IReadOnlyList<FsEntry> ListDirectory(string path) { Calls.Add("ListDirectory"); return inner.ListDirectory(path); }

        public Stream OpenRead(string path)
        {
            Calls.Add("OpenRead");
            return new ReadOnlyGuardStream(inner.OpenRead(path), () => WriteAttempts++);
        }
    }

    private sealed class ReadOnlyGuardStream(Stream inner, Action onWrite) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) { onWrite(); throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { onWrite(); throw new NotSupportedException(); }
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override async ValueTask DisposeAsync() { await inner.DisposeAsync(); await base.DisposeAsync(); }
    }
}
