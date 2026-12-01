using costats.Infrastructure.Claude;

namespace costats.Tests;

public class ClaudeUsageParserTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private const string FullPayload = """
    {
      "five_hour": { "utilization": 12.5, "resets_at": "2026-12-01T15:00:00.000000+00:00" },
      "seven_day": { "utilization": 45, "resets_at": "2026-12-06T18:00:00Z" },
      "seven_day_oauth_apps": { "utilization": 99, "resets_at": null },
      "seven_day_sonnet": { "utilization": 7, "resets_at": "2026-12-06T18:00:00Z" },
      "seven_day_opus": null,
      "seven_day_routines": { "utilization": 3, "resets_at": "2026-12-02T00:00:00Z" },
      "limits": [
        { "kind": "weekly_scoped", "group": "weekly", "percent": 0, "resets_at": "2026-12-06T18:00:00Z",
          "scope": { "model": { "id": "claude-fable-5", "display_name": "Fable" } } },
        { "kind": "weekly_scoped", "group": "weekly", "percent": 45,
          "scope": { "model": { "id": "all-models", "display_name": "All models" } } },
        { "kind": "weekly_scoped", "group": "weekly", "percent": true,
          "scope": { "model": { "id": "bogus", "display_name": "Bogus" } } },
        { "kind": "weekly_scoped", "group": "weekly", "percent": 10, "scope": { "model": { "display_name": "Fable" } } },
        "not-an-object"
      ],
      "extra_usage": { "is_enabled": true, "monthly_limit": 5000, "used_credits": 1234, "utilization": 24.68, "currency": "usd" },
      "cedar_ember": {
        "eligible": true,
        "grants": [
          { "resets_left": 2, "resets_total": 3, "paused": false, "starts_at": "2026-11-01T00:00:00Z", "ends_at": "2026-12-20T00:00:00Z" },
          { "resets_left": 1, "resets_total": 1, "paused": false, "starts_at": null, "ends_at": null },
          { "resets_left": 5, "paused": true },
          { "resets_left": 4, "paused": false, "starts_at": "2027-01-01T00:00:00Z" },
          { "resets_left": 4, "paused": false, "ends_at": "2026-11-30T00:00:00Z" },
          { "resets_left": 9, "resets_total": 2, "paused": false },
          { "resets_left": 1, "paused": false, "ends_at": "not-a-date" }
        ]
      },
      "iguana_necktie": { "limit_dollars": 50, "used_dollars": 12.5, "remaining_dollars": 37.5, "resets_at": "2026-12-31T00:00:00Z", "locked_reason": null }
    }
    """;

    [Fact]
    public void ParsesAllWindows()
    {
        var usage = ClaudeUsageParser.Parse(FullPayload, Now);

        Assert.Equal(12.5, usage.Session!.UsedPercent);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero), usage.Session.ResetsAt);
        Assert.Equal(45, usage.Weekly!.UsedPercent);
        Assert.Equal("Sonnet only", usage.ModelWeekly!.Title);
        Assert.Equal(7, usage.ModelWeekly.Window.UsedPercent);

        // Scoped limits first (Fable; "All models" and boolean percentages are skipped), then routines.
        Assert.Collection(
            usage.ExtraWindows,
            fable =>
            {
                Assert.Equal("claude-weekly-scoped-claude-fable-5", fable.Id);
                Assert.Equal("Fable only", fable.Title);
                Assert.Equal(0, fable.Window.UsedPercent);
            },
            sameNameNoId => Assert.Equal("claude-weekly-scoped-fable", sameNameNoId.Id),
            routines =>
            {
                Assert.Equal("claude-routines", routines.Id);
                Assert.Equal("Daily Routines", routines.Title);
                Assert.Equal(3, routines.Window.UsedPercent);
            });
    }

    [Fact]
    public void WeeklyFallsBackToOAuthApps()
    {
        var usage = ClaudeUsageParser.Parse("""{ "seven_day": null, "seven_day_oauth_apps": { "utilization": 20 } }""", Now);
        Assert.Null(usage.Session);
        Assert.Equal(20, usage.Weekly!.UsedPercent);
    }

    [Fact]
    public void MissingFiveHourStaysAbsent()
    {
        var usage = ClaudeUsageParser.Parse("""{ "five_hour": { "utilization": null }, "seven_day": { "utilization": 5 } }""", Now);
        Assert.Null(usage.Session);
        Assert.NotNull(usage.Weekly);
    }

    [Fact]
    public void ResetCreditsCountOnlyAvailableGrants()
    {
        var usage = ClaudeUsageParser.Parse(FullPayload, Now);

        // 2 (started, unexpired) + 1 (no bounds); paused, future, expired and malformed grants are dropped.
        var resets = usage.ResetCredits!;
        Assert.Equal(3, resets.Count);
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), resets.NextExpiry);
        Assert.Null(resets.Expirations[^1]); // no-expiry resets sort last
    }

    [Fact]
    public void ResetCreditsRequireEligibilityAndBoundedInventory()
    {
        Assert.Null(ClaudeUsageParser.Parse("""{ "cedar_ember": { "eligible": false, "grants": [ { "resets_left": 1, "paused": false } ] } }""", Now).ResetCredits);
        Assert.Null(ClaudeUsageParser.Parse("""{ "cedar_ember": { "eligible": true, "grants": [ { "resets_left": 51, "paused": false } ] } }""", Now).ResetCredits);

        var tooMany = string.Join(",", Enumerable.Repeat("""{ "resets_left": 0, "paused": false }""", 201));
        Assert.Null(ClaudeUsageParser.Parse($$"""{ "cedar_ember": { "eligible": true, "grants": [ {{tooMany}} ] } }""", Now).ResetCredits);
    }

    [Fact]
    public void CloudCreditsAreDollarsNotCents()
    {
        var cloud = ClaudeUsageParser.Parse(FullPayload, Now).CloudCredits!;
        Assert.Equal(50m, cloud.LimitDollars);
        Assert.Equal(37.5m, cloud.RemainingDollars);
        Assert.Equal(12.5m, cloud.UsedDollars);
        Assert.False(cloud.IsLocked);
    }

    [Theory]
    [InlineData("""{ "limit_dollars": 20, "used_dollars": 5 }""", 15)]
    [InlineData("""{ "limit_dollars": 20, "used_dollars": 5, "remaining_dollars": 10 }""", 10)]
    public void CloudCreditsPreferReportedRemaining(string block, double expectedRemaining)
    {
        var cloud = ClaudeUsageParser.Parse($$"""{ "iguana_necktie": {{block}} }""", Now).CloudCredits!;
        Assert.Equal((decimal)expectedRemaining, cloud.RemainingDollars);
    }

    [Theory]
    [InlineData("""{ "limit_dollars": 0, "used_dollars": 0 }""")]
    [InlineData("""{ "limit_dollars": 10 }""")]
    [InlineData("""{ "limit_dollars": 10, "used_dollars": 11 }""")]
    [InlineData("""{ "limit_dollars": 10, "used_dollars": 1, "resets_at": "garbage" }""")]
    public void MalformedCloudCreditsAreOmitted(string block)
    {
        var usage = ClaudeUsageParser.Parse($$"""{ "seven_day": { "utilization": 1 }, "iguana_necktie": {{block}} }""", Now);
        Assert.Null(usage.CloudCredits);
        Assert.NotNull(usage.Weekly);
    }

    [Fact]
    public void OAuthExtraUsageIsConvertedFromCents()
    {
        var credentials = new ClaudeCredentials("t", null, null, ["user:profile"], "max", "default_claude_max_20x");
        var snapshot = ClaudeOAuthClient.Map(ClaudeUsageParser.Parse(FullPayload, Now), credentials, Now);

        Assert.Equal(12.34m, snapshot.ExtraUsage!.Used);
        Assert.Equal(50m, snapshot.ExtraUsage.Limit);
        Assert.Equal("USD", snapshot.ExtraUsage.Currency);
        Assert.False(snapshot.ExtraUsage.IsSpendLimit);
        Assert.Equal("Max 20x", snapshot.Plan);
        Assert.Equal(ClaudeDataSource.OAuth, snapshot.Source);
    }

    [Fact]
    public void AccountWithoutAnyLimitsIsReportedAsUnavailable()
    {
        var credentials = new ClaudeCredentials("t", null, null, [], null, null);
        var ex = Assert.Throws<ClaudeFetchException>(() =>
            ClaudeOAuthClient.Map(ClaudeUsageParser.Parse("""{ "five_hour": null, "seven_day": null }""", Now), credentials, Now));
        Assert.Equal(ClaudeFetchErrorKind.QuotaUnavailable, ex.Kind);
    }

    [Fact]
    public void SpendOnlyAccountUsesSpendLimit()
    {
        var credentials = new ClaudeCredentials("t", null, null, [], "enterprise", null);
        var snapshot = ClaudeOAuthClient.Map(
            ClaudeUsageParser.Parse("""{ "extra_usage": { "is_enabled": true, "monthly_limit": 100000, "used_credits": 2500 } }""", Now),
            credentials,
            Now);
        Assert.True(snapshot.ExtraUsage!.IsSpendLimit);
        Assert.Equal(25m, snapshot.ExtraUsage.Used);
        Assert.Equal(1000m, snapshot.ExtraUsage.Limit);
    }

    [Fact]
    public void MonthlyCapResetsAtNextMonthUtc()
    {
        Assert.Equal(
            new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            ClaudeExtraUsage.NextMonthlyReset(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero)));

        // Dec 31 22:00 in UTC-8 is already January in UTC, so the cap rolls over on Feb 1.
        Assert.Equal(
            new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero),
            ClaudeExtraUsage.NextMonthlyReset(new DateTimeOffset(2026, 12, 31, 22, 0, 0, TimeSpan.FromHours(-8))));
    }
}
