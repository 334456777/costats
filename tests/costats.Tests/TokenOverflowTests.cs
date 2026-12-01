using costats.Core.Pulse;

namespace costats.Tests;

public class TokenOverflowTests
{
    [Fact]
    public void LedgerTotalsAboveInt32DoNotWrapNegative()
    {
        // A month of heavy Claude Code use: billions of cache-read tokens.
        var day = new TokenLedger
        {
            StandardInput = 50_000_000,
            CachedInput = 1_900_000_000,
            GeneratedOutput = 40_000_000,
            CacheWriteInput = 120_000_000
        };

        var month = Enumerable.Repeat(day, 30).Aggregate(TokenLedger.Empty, (acc, d) => acc.Combine(d));

        Assert.Equal(57_000_000_000L, month.CachedInput);
        Assert.Equal(63_300_000_000L, month.TotalConsumed);
        Assert.True(month.TotalConsumed > int.MaxValue);
    }

    [Fact]
    public void LedgerSaturatesAtInt64Max()
    {
        var huge = new TokenLedger
        {
            StandardInput = long.MaxValue - 5,
            CachedInput = long.MaxValue,
            GeneratedOutput = 10,
            CacheWriteInput = 10
        };

        Assert.Equal(long.MaxValue, huge.TotalConsumed);
        Assert.Equal(long.MaxValue, huge.Combine(huge).StandardInput);
    }

    [Fact]
    public void SaturatingAddIgnoresNegativeInputs()
    {
        Assert.Equal(5, SaturatingMath.Add(-10, 5));
        Assert.Equal(long.MaxValue, SaturatingMath.Add(long.MaxValue, 1));
    }

    [Fact]
    public void FormatsBillionsOfTokens()
    {
        Assert.Equal("63.3B", UsageFormatter.FormatTokenCount(63_300_000_000L));
    }
}
