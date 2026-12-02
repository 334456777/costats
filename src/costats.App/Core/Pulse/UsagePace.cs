namespace costats.Core.Pulse;

/// <summary>
/// Usage against an even pace through the window: how far ahead or behind it is, and whether
/// the quota lasts until the reset at the current rate.
/// </summary>
public sealed record UsagePace(
    PaceStage Stage,
    double DeltaPercent,
    double ExpectedUsedPercent,
    double ActualUsedPercent,
    TimeSpan? EtaUntilExhausted,
    bool WillLastToReset)
{
    /// <summary>Pace for a usage window; null when the reset is unknown or the window has not started.</summary>
    /// <param name="usedPercent">The current usage as a percentage (0-100).</param>
    /// <param name="resetsAt">When the window resets.</param>
    /// <param name="windowDuration">The total window duration.</param>
    /// <param name="now">The current time.</param>
    public static UsagePace? Calculate(
        double usedPercent,
        DateTimeOffset? resetsAt,
        TimeSpan windowDuration,
        DateTimeOffset? now = null)
    {
        if (resetsAt is null || windowDuration <= TimeSpan.Zero)
        {
            return null;
        }

        var currentTime = now ?? DateTimeOffset.UtcNow;
        var timeUntilReset = resetsAt.Value - currentTime;
        if (timeUntilReset <= TimeSpan.Zero)
        {
            return null;
        }

        var elapsed = windowDuration - timeUntilReset;
        if (elapsed <= TimeSpan.Zero)
        {
            return null;
        }

        var elapsedRatio = elapsed.TotalSeconds / windowDuration.TotalSeconds;
        var expected = Math.Clamp(elapsedRatio * 100, 0, 100);
        var actual = Math.Clamp(usedPercent, 0, 100);

        // Negative delta = behind (quota in reserve), positive delta = ahead (burning through quota).
        var delta = actual - expected;

        // At the rate so far, does the quota last until the reset, and if not, when does it run out?
        TimeSpan? eta = null;
        var willLastToReset = actual == 0;
        if (actual > 0)
        {
            var percentPerSecond = actual / elapsed.TotalSeconds;
            var secondsLeft = (100 - actual) / percentPerSecond;
            if (secondsLeft >= timeUntilReset.TotalSeconds)
            {
                willLastToReset = true;
            }
            else
            {
                eta = TimeSpan.FromSeconds(secondsLeft);
            }
        }

        return new UsagePace(GetStage(delta), delta, expected, actual, eta, willLastToReset);
    }

    private static PaceStage GetStage(double delta)
    {
        var absDelta = Math.Abs(delta);
        if (absDelta <= 2) return PaceStage.OnTrack;
        if (absDelta <= 6) return delta >= 0 ? PaceStage.SlightlyAhead : PaceStage.SlightlyBehind;
        if (absDelta <= 12) return delta >= 0 ? PaceStage.Ahead : PaceStage.Behind;
        return delta >= 0 ? PaceStage.FarAhead : PaceStage.FarBehind;
    }
}

public enum PaceStage
{
    OnTrack,
    SlightlyAhead,
    Ahead,
    FarAhead,
    SlightlyBehind,
    Behind,
    FarBehind
}
