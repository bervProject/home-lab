namespace BackupManager.Core.Storage;

/// <summary>
/// Paces transfers so the combined rate across all uploads stays at or below the configured limit
/// (Requirement 6.8). Share one instance between uploads.
/// </summary>
public sealed class BandwidthLimiter(S3UploadOptions options, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _lock = new();
    private DateTimeOffset _nextFree = DateTimeOffset.MinValue;

    /// <summary>Waits until <paramref name="bytes"/> may be sent.</summary>
    public async Task AcquireAsync(int bytes, CancellationToken ct)
    {
        var limit = options.BandwidthLimitBytesPerSecond;
        if (limit <= 0 || bytes <= 0) return;

        TimeSpan wait;
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            var start = _nextFree > now ? _nextFree : now;
            _nextFree = start + TimeSpan.FromSeconds((double)bytes / limit);
            wait = start - now;
        }

        if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, ct);
    }
}

/// <summary>Read-only stream wrapper that asks the limiter before handing out each chunk.</summary>
internal sealed class ThrottledStream(Stream inner, BandwidthLimiter limiter, CancellationToken ct) : Stream
{
    private const int MaxChunk = 32 * 1024;

    public override bool CanRead => true;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = Math.Min(buffer.Length, MaxChunk);
        await limiter.AcquireAsync(count, cancellationToken.CanBeCanceled ? cancellationToken : ct);
        return await inner.ReadAsync(buffer[..count], cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask().GetAwaiter().GetResult();

    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
