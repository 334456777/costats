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
        Assert.Equal("Pace: 36% in deficit · Runs out in 1d", UsageFormatter.FormatPace(pace, Now));
    }

    [Fact]
    public void NoPaceWithoutAResetTimeOrAfterTheReset()
    {
        Assert.Null(UsagePace.Calculate(10, null, TimeSpan.FromHours(5), Now));
        Assert.Null(UsagePace.Calculate(10, Now.AddMinutes(-1), TimeSpan.FromHours(5), Now));
    }
}
