namespace Bank.Withdrawals.Events;

/// <summary>
/// How long the outbox relay waits before its next cycle.
/// Pure function (no clock, no randomness of its own) so it can be unit-tested with plain values.
/// </summary>
public static class OutboxBackoff
{
    /// <param name="consecutiveFailures">Failed cycles in a row; 0 after a successful cycle.</param>
    /// <param name="pollInterval">Normal wait between cycles when everything works.</param>
    /// <param name="maxDelay">Cap for the wait while failing.</param>
    /// <param name="random">A value in [0, 1) used for jitter.</param>
    /// <returns>
    /// pollInterval when healthy. Otherwise pollInterval × 2^failures, capped at maxDelay,
    /// then randomised into [half, full] of that ("equal jitter"), so several relay
    /// instances that failed together do not all retry at the same moment.
    /// </returns>
    public static TimeSpan NextDelay(int consecutiveFailures, TimeSpan pollInterval, TimeSpan maxDelay, double random)
    {
        if (consecutiveFailures <= 0)
            return pollInterval;

        var exponent = Math.Min(consecutiveFailures, 30);                 // avoid overflow; the cap is hit long before
        var ticks = Math.Min(pollInterval.Ticks * Math.Pow(2, exponent), maxDelay.Ticks);
        var half = ticks / 2;
        return TimeSpan.FromTicks((long)(half + half * Math.Clamp(random, 0, 1)));
    }
}
