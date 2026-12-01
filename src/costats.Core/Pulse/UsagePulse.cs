namespace costats.Core.Pulse;

public sealed record UsagePulse(
    string ProviderId,
    DateTimeOffset CapturedAt,
    long? SessionUsed,
    long? SessionLimit,
    long? WeekUsed,
    long? WeekLimit,
    MonetaryBucket? SpendingBucket,
    ConsumptionDigest? Consumption,
    QuotaWindow? SessionWindow,
    QuotaWindow? WeekWindow,
    IReadOnlyList<QuotaLane>? ExtraLanes = null,
    IReadOnlyList<DetailRow>? Details = null)
{
    /// <summary>
    /// Precise session utilization (0-100) when the source reports percentages.
    /// Preferred over the rounded <see cref="SessionUsed"/>/<see cref="SessionLimit"/> pair.
    /// </summary>
    public double? SessionPercent { get; init; }

    /// <summary>Precise weekly utilization (0-100) when the source reports percentages.</summary>
    public double? WeekPercent { get; init; }
}
