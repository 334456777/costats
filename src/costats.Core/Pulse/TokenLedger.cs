namespace costats.Core.Pulse;

/// <summary>
/// Tracks token consumption across different categories.
/// All counters are 64-bit and combine with saturating arithmetic: a month of
/// heavy Claude Code use easily produces billions of cache-read tokens, which
/// overflowed the previous 32-bit counters into negative totals.
/// </summary>
public sealed record TokenLedger
{
    public required long StandardInput { get; init; }
    public required long CachedInput { get; init; }
    public required long GeneratedOutput { get; init; }
    public long CacheWriteInput { get; init; } // Claude-specific

    public long TotalConsumed => SaturatingMath.Add(StandardInput, CachedInput, GeneratedOutput, CacheWriteInput);
    public long NetInput => SaturatingMath.Add(StandardInput, CacheWriteInput); // Excludes cache reads

    public static TokenLedger Empty => new()
    {
        StandardInput = 0,
        CachedInput = 0,
        GeneratedOutput = 0,
        CacheWriteInput = 0
    };

    public TokenLedger Combine(TokenLedger other) => new()
    {
        StandardInput = SaturatingMath.Add(StandardInput, other.StandardInput),
        CachedInput = SaturatingMath.Add(CachedInput, other.CachedInput),
        GeneratedOutput = SaturatingMath.Add(GeneratedOutput, other.GeneratedOutput),
        CacheWriteInput = SaturatingMath.Add(CacheWriteInput, other.CacheWriteInput)
    };
}

/// <summary>
/// Consumption record for a specific time period with cost attached.
/// </summary>
public sealed record ConsumptionSlice
{
    public required DateOnly Period { get; init; }
    public required string ModelIdentifier { get; init; }
    public required TokenLedger Tokens { get; init; }
    public required decimal ComputedCostUsd { get; init; }
}

/// <summary>
/// Aggregated consumption summary over a time window.
/// </summary>
public sealed record ConsumptionDigest
{
    public required TokenLedger TodayTokens { get; init; }
    public required decimal TodayCostUsd { get; init; }
    public required TokenLedger RollingWindowTokens { get; init; }
    public required decimal RollingWindowCostUsd { get; init; }
    public required int RollingWindowDays { get; init; }
    public required IReadOnlyList<ConsumptionSlice> DailyBreakdown { get; init; }
    public required DateTimeOffset ComputedAt { get; init; }

    public static ConsumptionDigest None => new()
    {
        TodayTokens = TokenLedger.Empty,
        TodayCostUsd = 0,
        RollingWindowTokens = TokenLedger.Empty,
        RollingWindowCostUsd = 0,
        RollingWindowDays = 30,
        DailyBreakdown = [],
        ComputedAt = DateTimeOffset.UtcNow
    };
}
