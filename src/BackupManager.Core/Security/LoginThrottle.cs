namespace BackupManager.Core.Security;

/// <summary>
/// Locks login after consecutive failures (Requirement 13.4). Single user, so the counter is global.
/// State is in memory and resets on restart.
/// </summary>
public sealed class LoginThrottle(TimeProvider time, int maxFailures = 5, TimeSpan? lockoutDuration = null)
{
    public static readonly TimeSpan DefaultLockout = TimeSpan.FromMinutes(15);

    private readonly object _gate = new();
    private readonly TimeSpan _lockout = lockoutDuration ?? DefaultLockout;
    private int _failures;
    private DateTimeOffset? _lockedUntil;

    /// <summary>True if attempts are currently rejected; <paramref name="retryAfter"/> is the remaining time.</summary>
    public bool IsLockedOut(out TimeSpan retryAfter)
    {
        lock (_gate)
        {
            if (_lockedUntil is { } until)
            {
                var remaining = until - time.GetUtcNow();
                if (remaining > TimeSpan.Zero)
                {
                    retryAfter = remaining;
                    return true;
                }
                _lockedUntil = null;
                _failures = 0;
            }
            retryAfter = TimeSpan.Zero;
            return false;
        }
    }

    public void RecordFailure()
    {
        lock (_gate)
        {
            if (_lockedUntil is not null) return;
            if (++_failures >= maxFailures) _lockedUntil = time.GetUtcNow() + _lockout;
        }
    }

    public void RecordSuccess()
    {
        lock (_gate)
        {
            _failures = 0;
            _lockedUntil = null;
        }
    }
}
