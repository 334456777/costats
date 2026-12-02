using costats.App.ViewModels;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Claude;

namespace costats.Tests;

public class ClaudeWebAdminBuilderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("sk-ant-sid01-abc", "sk-ant-sid01-abc")]
    [InlineData("sessionKey=sk-ant-sid01-abc; other=1", "sk-ant-sid01-abc")]
    [InlineData("Cookie: lang=en; sessionKey=sk-ant-sid01-xyz", "sk-ant-sid01-xyz")]
    [InlineData("random-text", null)]
    [InlineData("", null)]
    public void ExtractsSessionKey(string input, string? expected)
    {
        Assert.Equal(expected, ClaudeWebClient.ExtractSessionKey(input));
    }

    [Fact]
    public void PrefersChatOrganization()
    {
        var org = ClaudeWebClient.SelectOrganization("""
        [ { "uuid": "api-only", "name": "API", "capabilities": ["api"] },
          { "uuid": "chat-org", "name": " Personal ", "capabilities": ["chat", "claude_pro"] } ]
        """);
        Assert.Equal("chat-org", org!.Uuid);
        Assert.Equal("Personal", org.Name);
    }

    [Fact]
    public void ScheduledEndingTakesPrecedenceOverRenewal()
    {
        var dates = ClaudeWebClient.ParseSubscription("""
        { "status": "canceled", "next_charge_at": "2026-12-15T00:00:00Z", "next_charge_date": null,
          "plan_ending_at": null, "plan_ending_before": "2026-12-20" }
        """)!;
        Assert.Null(dates.RenewsAt);
        Assert.True(dates.ExpiresAt!.IsDateOnly);
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), dates.ExpiresAt.Date);

        var renew = ClaudeWebClient.ParseSubscription("""
        { "status": "active", "next_charge_at": "2026-12-15T08:30:00Z", "next_charge_date": "2026-12-15",
          "plan_ending_at": null, "plan_ending_before": null }
        """)!;
        Assert.False(renew.RenewsAt!.IsDateOnly);

        Assert.Null(ClaudeWebClient.ParseSubscription("""{ "status": "active" }"""));
    }

    [Fact]
    public void ParsesOverageAndPrepaid()
    {
        var overage = ClaudeWebClient.ParseOverage("""{ "is_enabled": true, "monthly_credit_limit": 2000, "used_credits": 150, "currency": "eur" }""")!;
        Assert.Equal(1.5m, overage.Used);
        Assert.Equal(20m, overage.Limit);
        Assert.Equal("EUR", overage.Currency);
        Assert.Null(ClaudeWebClient.ParseOverage("""{ "is_enabled": false, "monthly_credit_limit": 2000, "used_credits": 150, "currency": "usd" }"""));

        var prepaid = ClaudeWebClient.ParsePrepaid("""{ "amount": 1234, "currency": "usd" }""")!;
        Assert.Equal(12.34m, prepaid.Amount);
    }

    [Fact]
    public void ParsesAccountPlan()
    {
        var account = ClaudeWebClient.ParseAccount("""
        { "email_address": "me@example.com", "memberships": [
          { "organization": { "uuid": "o1", "rate_limit_tier": "default_claude_max_5x", "billing_type": "stripe_subscription" } } ] }
        """, "o1")!;
        Assert.Equal("me@example.com", account.Email);
        Assert.Equal("Max 5x", account.Plan);
    }

    [Fact]
    public void AdminApiAggregatesCentsAndWorkspaces()
    {
        var today = DateOnly.FromDateTime(Now.UtcDateTime);
        var cost = $$"""
        { "data": [
            { "starting_at": "{{today:yyyy-MM-dd}}T00:00:00Z", "ending_at": "x", "results": [
                { "amount": "250.5", "currency": "USD", "description": "Claude Sonnet", "workspace_id": "wrk_a" },
                { "amount": "100", "currency": "USD", "description": "Claude Opus", "workspace_id": null } ] },
            { "starting_at": "{{today.AddDays(-3):yyyy-MM-dd}}T00:00:00Z", "ending_at": "x", "results": [
                { "amount": "1000", "currency": "USD", "workspace_id": "wrk_a" } ] },
            { "starting_at": "{{today.AddDays(-20):yyyy-MM-dd}}T00:00:00Z", "ending_at": "x", "results": [
                { "amount": "500", "currency": "USD", "workspace_id": "wrk_b" } ] } ],
          "has_more": false }
        """;
        var usage = $$"""
        { "data": [ { "starting_at": "{{today:yyyy-MM-dd}}T00:00:00Z", "ending_at": "x", "results": [
            { "uncached_input_tokens": 3000000000, "cache_read_input_tokens": 2000000000, "output_tokens": 5,
              "cache_creation": { "ephemeral_1h_input_tokens": 10, "ephemeral_5m_input_tokens": 20 }, "model": "claude-sonnet-4-5" } ] } ] }
        """;

        var snapshot = ClaudeAdminApiClient.Build([cost], [usage], today, includeWorkspaces: true, Now);

        Assert.Equal(3.505m, snapshot.TodayUsd);
        Assert.Equal(13.505m, snapshot.Last7DaysUsd);
        Assert.Equal(18.505m, snapshot.Last30DaysUsd);
        Assert.Equal(5_000_000_035L, snapshot.Last30DaysTokens);
        Assert.Equal(["wrk_a", "wrk_b", "Default"], snapshot.Workspaces!.Select(w => w.Name));
    }

    [Fact]
    public void BuilderShowsSpendOnlyAccountsAsMonthlyMeter()
    {
        var snapshot = new ClaudeUsageSnapshot
        {
            Source = ClaudeDataSource.OAuth,
            FetchedAt = Now,
            ExtraUsage = new ClaudeExtraUsage(25m, 100m, "USD", IsSpendLimit: true),
            Plan = "Enterprise"
        };

        var reading = Build(snapshot);

        var lane = Assert.Single(reading.Usage!.ExtraLanes!);
        Assert.Equal("claude-extra-usage", lane.Id);
        Assert.Equal("Spend limit", lane.Title);
        Assert.Equal(25, lane.UsedPercent);
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), lane.ResetsAt);
        Assert.Null(reading.Usage.SessionUsed);
        Assert.Null(reading.Usage.SpendingBucket);
    }

    [Fact]
    public void BuilderMapsQuotaCreditsAndStaleness()
    {
        var snapshot = new ClaudeUsageSnapshot
        {
            Source = ClaudeDataSource.Cli,
            FetchedAt = Now.AddMinutes(-40),
            Session = new ClaudeRateWindow(12.6, Now.AddHours(2)),
            Weekly = new ClaudeRateWindow(45, Now.AddDays(3)),
            ExtraWindows = [new ClaudeNamedWindow("claude-weekly-scoped-fable", "Fable only", new ClaudeRateWindow(3, Now.AddDays(3)))],
            ExtraUsage = new ClaudeExtraUsage(5m, 50m, "USD", false),
            ResetCredits = new ClaudeResetCredits([Now.AddDays(2), null]),
            CloudCredits = new ClaudeCloudCredits(50m, 10m, 40m, Now.AddDays(10), false),
            Email = "me@example.com",
            Plan = "Max 5x"
        };

        var fresh = Build(snapshot);
        Assert.Equal(12.6, fresh.Usage!.SessionPercent);
        Assert.Equal(13, fresh.Usage.SessionUsed);
        Assert.Equal("Fable only", Assert.Single(fresh.Usage.ExtraLanes!).Title);
        Assert.Equal(BucketKind.OverageSpend, fresh.Usage.SpendingBucket!.Kind);
        Assert.Contains(fresh.Usage.Details!, d => d.Id == "claude-reset-credits" && d.Value == "2 available");
        Assert.Contains(fresh.Usage.Details!, d => d.Id == "claude-cloud-credits" && d.Value.StartsWith("$40.00 of $50.00", StringComparison.Ordinal));
        Assert.Equal("Max 5x", fresh.Identity!.Plan);
        Assert.Equal(ReadingConfidence.High, fresh.Confidence);

        // Saved resets are live-only: stale data never shows them.
        var stale = Build(snapshot, stale: true, error: "Claude CLI timed out");
        Assert.DoesNotContain(stale.Usage!.Details!, d => d.Id == "claude-reset-credits");
        Assert.StartsWith("Stale", stale.StatusSummary);
        Assert.Equal("Claude CLI timed out", stale.Error);
    }

    [Fact]
    public void BuilderHonorsVisibilitySettings()
    {
        var snapshot = new ClaudeUsageSnapshot
        {
            Source = ClaudeDataSource.OAuth,
            FetchedAt = Now,
            Weekly = new ClaudeRateWindow(10, null),
            ModelWeekly = new ClaudeNamedWindow("claude-weekly-sonnet", "Sonnet only", new ClaudeRateWindow(1, null)),
            CloudCredits = new ClaudeCloudCredits(50m, 10m, 40m, null, false)
        };

        var reading = Build(snapshot, settings: new AppSettings { ClaudeShowModelWindows = false, ClaudeShowCredits = false });

        Assert.Empty(reading.Usage!.ExtraLanes!);
        Assert.DoesNotContain(reading.Usage.Details!, d => d.Id == "claude-cloud-credits");
    }

    [Fact]
    public void DegradedStatusGetsItsOwnCardNotADetailRow()
    {
        var health = new ServiceHealth("major", "Partial outage", Now);
        var reading = Build(new ClaudeUsageSnapshot { Source = ClaudeDataSource.OAuth, FetchedAt = Now, Weekly = new ClaudeRateWindow(1, null) }, health: health);
        Assert.Equal(health, reading.Health);
        Assert.Empty(reading.Usage!.Details!);

        var vm = ProviderPulseViewModel.FromReading(reading, "claude", "Claude");
        Assert.True(vm.HasServiceIssue);
        Assert.Equal("Partial outage", vm.ServiceStatusText);
        Assert.Equal("Critical", vm.ServiceStatusTone);

        var minor = ProviderPulseViewModel.FromReading(
            reading with { Health = new ServiceHealth("minor", "Partially Degraded Service", Now) }, "claude", "Claude");
        Assert.Equal("Partially Degraded Service", minor.ServiceStatusText);
        Assert.Equal("Warning", minor.ServiceStatusTone);

        var healthy = ProviderPulseViewModel.FromReading(reading with { Health = health with { Indicator = "none" } }, "claude", "Claude");
        Assert.False(healthy.HasServiceIssue);

        Assert.Equal("minor", ClaudeStatusPageClient.Parse("""{ "status": { "indicator": "minor", "description": "Minor Service Outage" } }""", Now)!.Indicator);
    }

    private static ProviderReading Build(
        ClaudeUsageSnapshot snapshot,
        bool stale = false,
        string? error = null,
        AppSettings? settings = null,
        ServiceHealth? health = null)
        => ClaudeReadingBuilder.Build(new ClaudeReadingBuilder.Inputs(
            "claude", "Claude", snapshot, stale, error, null, null, null, health, settings ?? new AppSettings(), Now));
}
