namespace BackupManager.Core.Storage;

/// <summary>Pure retry delay calculation (Requirement 6.5, Property 15).</summary>
public static class RetryPolicy
{
    /// <summary>
    /// Exponential backoff with equal jitter. <paramref name="attempt"/> is 1 for the first retry.
    /// The result is always between zero and <paramref name="maxDelay"/>.
    /// </summary>
    /// <param name="jitter">A value in [0, 1]. Out-of-range or NaN values are clamped.</param>
    public static TimeSpan ComputeDelay(int attempt, TimeSpan baseDelay, TimeSpan maxDelay, double jitter)
    {
        if (baseDelay <= TimeSpan.Zero || maxDelay <= TimeSpan.Zero) return TimeSpan.Zero;
        if (double.IsNaN(jitter)) jitter = 0;
        jitter = Math.Clamp(jitter, 0.0, 1.0);

        var exponent = Math.Clamp(attempt - 1, 0, 30);
        var ceilingMs = Math.Min(baseDelay.TotalMilliseconds * Math.Pow(2, exponent), maxDelay.TotalMilliseconds);
        var delayMs = ceilingMs / 2 + ceilingMs / 2 * jitter;
        return TimeSpan.FromMilliseconds(Math.Clamp(delayMs, 0, maxDelay.TotalMilliseconds));
    }
}
