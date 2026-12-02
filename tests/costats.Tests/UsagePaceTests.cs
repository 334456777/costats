using costats.Core.Pulse;

namespace costats.Tests;

public class UsagePaceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ExpectedPositionIsTheElapsedShareOfTheWindow()
    {
        // 5-hour session, 2.5h left: an even rate would have used 50% by now.
        var pace = UsagePace.Calculate(30, Now.AddHours(2.5), TimeSpan.FromHours(5), Now)!;

        Assert.Equal(50, pace.ExpectedUsedPercent, 6);
        Assert.Equal(-20, pace.DeltaPercent, 6);
        Assert.Equal(PaceStage.FarBehind, pace.Stage);
        Assert.True(pace.WillLastToReset);
    }

    [Fact]
    public void RunningAheadReportsWhenTheQuotaRunsOut()
    {
        // Weekly window, 1 day in (≈14.3% expected) with 50% used: out of quota in another day.
        var pace = UsagePace.Calculate(50, Now.AddDays(6), TimeSpan.FromDays(7), Now)!;

        Assert.Equal(100.0 / 7, pace.ExpectedUsedPercent, 6);
        Assert.Equal(PaceStage.FarAhead, pace.Stage);
        Assert.False(pace.WillLastToReset);
        Assert.Equal(TimeSpan.FromDays(1).TotalHours, pace.EtaUntilExhausted!.Value.TotalHours, 3);
        Assert.Equal("比匀速多用 36% · 约 1 天后用完", UsageFormatter.FormatPace(pace));
    }

    [Theory]
    [InlineData(45, "45 分钟")]
    [InlineData(60, "1 小时")]
    [InlineData(233, "3 小时 53 分钟")]
    [InlineData(1440, "1 天")]
    [InlineData(3180, "2 天 5 小时")]
    public void DurationsAreChinese(int minutes, string expected)
    {
        Assert.Equal(expected, UsageFormatter.FormatDuration(TimeSpan.FromMinutes(minutes)));
    }

    [Theory]
    [InlineData(9_876L, "9876")]
    [InlineData(15_000L, "1.5万")]
    [InlineData(21_800_000L, "2180万")]
    [InlineData(2_180_000_000L, "21.8亿")]
    public void TokenCountsUseWanAndYi(long tokens, string expected)
    {
        Assert.Equal(expected, UsageFormatter.FormatTokenCount(tokens));
    }

    [Fact]
    public void RelativeTimesAndResetsAreChinese()
    {
        Assert.Equal("刚刚", UsageFormatter.FormatRelativeTime(Now.AddSeconds(-20), Now));
        Assert.Equal("5 分钟前", UsageFormatter.FormatRelativeTime(Now.AddMinutes(-5), Now));
        Assert.Equal("3 小时前", UsageFormatter.FormatRelativeTime(Now.AddHours(-3), Now));
        Assert.Equal("即将", UsageFormatter.Until(Now.AddMinutes(-1), Now));
        Assert.Equal("1 分钟后", UsageFormatter.Until(Now.AddSeconds(10), Now));
    }

    [Fact]
    public void NoPaceWithoutAResetTimeOrAfterTheReset()
    {
        Assert.Null(UsagePace.Calculate(10, null, TimeSpan.FromHours(5), Now));
        Assert.Null(UsagePace.Calculate(10, Now.AddMinutes(-1), TimeSpan.FromHours(5), Now));
    }
}
