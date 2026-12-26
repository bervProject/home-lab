namespace BackupManager.Core.Notifications;

/// <summary>
/// Suppresses identical alerts within an interval (Requirement 12.8). The clock is passed in, so the logic is pure and testable.
/// An alert is allowed when no identical alert was allowed within the last <c>interval</c> (inclusive boundary: exactly
/// <c>interval</c> later is allowed).
/// </summary>
public sealed class AlertThrottle(TimeSpan interval)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _lastSent = new(StringComparer.Ordinal);

    /// <summary>Returns true and records <paramref name="now"/> when the alert may be sent.</summary>
    public bool TryAcquire(string key, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_lastSent.TryGetValue(key, out var last) && now - last < interval)
                return false;

            _lastSent[key] = now;
            Prune(now);
            return true;
        }
    }

    /// <summary>Forgets a key, so a failed delivery does not suppress the next attempt.</summary>
    public void Release(string key)
    {
        lock (_gate) _lastSent.Remove(key);
    }

    private void Prune(DateTimeOffset now)
    {
        if (_lastSent.Count < 256) return;
        foreach (var expired in _lastSent.Where(kv => now - kv.Value >= interval).Select(kv => kv.Key).ToList())
            _lastSent.Remove(expired);
    }
}
