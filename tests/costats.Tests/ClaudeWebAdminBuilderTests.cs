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
        Assert.Equal(["wrk_a", "wrk_b", "默认"], snapshot.Workspaces!.Select(w => w.Name));
    }

    [Fact]
    public void AdminApiSkipsMalformedEntriesInsteadOfFailing()
    {
        var today = DateOnly.FromDateTime(Now.UtcDateTime);
        var cost = $$"""
        { "data": [
            "not a bucket",
            { "starting_at": 42, "results": [ { "amount": "999" } ] },
            { "starting_at": "{{today:yyyy-MM-dd}}T00:00:00Z", "results": [ 7, null, { "amount": "150" } ] } ] }
        """;
        var usage = $$"""
        { "data": [ { "starting_at": "{{today:yyyy-MM-dd}}T00:00:00Z", "results": [
            "x", { "output_tokens": 1e400, "cache_creation": "none" } ] } ] }
        """;

        var snapshot = ClaudeAdminApiClient.Build([cost, "[]"], [usage], today, includeWorkspaces: false, Now);

        Assert.Equal(1.5m, snapshot.TodayUsd);
        Assert.Equal(long.MaxValue, snapshot.Last30DaysTokens);
    }

    [Fact]
    public void StatusPageParseIgnoresUnexpectedShapes()
    {
        Assert.Null(ClaudeStatusPageClient.Parse("[1, 2]", Now));
        Assert.Null(ClaudeStatusPageClient.Parse("""{ "status": "up" }""", Now));
        Assert.Equal("", ClaudeStatusPageClient.Parse("""{ "status": { "indicator": 3 } }""", Now)!.Indicator);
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
        Assert.Equal("支出上限", lane.Title);
        Assert.Equal("$25.00 / $100.00", lane.Spend);
        Assert.Equal(25, lane.UsedPercent);
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), lane.ResetsAt);
        Assert.Null(reading.Usage.Session);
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
            ExtraWindows = [new ClaudeNamedWindow("claude-weekly-scoped-fable", "仅 Fable", new ClaudeRateWindow(3, Now.AddDays(3)))],
            ExtraUsage = new ClaudeExtraUsage(5m, 50m, "USD", false),
            ResetCredits = new ClaudeResetCredits([Now.AddDays(2), null]),
            CloudCredits = new ClaudeCloudCredits(50m, 10m, 40m, Now.AddDays(10), false),
            Email = "me@example.com",
            Plan = "Max 5x"
        };

        var fresh = Build(snapshot);
        Assert.Equal(12.6, fresh.Usage!.Session!.UsedPercent);
        Assert.Equal(TimeSpan.FromHours(5), fresh.Usage.Session.Window);
        Assert.Equal("每周额度", fresh.Usage.Week!.Title);
        Assert.Equal("仅 Fable", Assert.Single(fresh.Usage.ExtraLanes).Title);
        Assert.Equal(BucketKind.OverageSpend, fresh.Usage.SpendingBucket!.Kind);
        Assert.Contains(fresh.Usage.Details!, d => d.Id == "claude-reset-credits" && d.Value == "可用 2 次");
        Assert.Contains(fresh.Usage.Details!, d => d.Id == "claude-cloud-credits" && d.Value == "剩余 $40.00 / $50.00");
        Assert.Equal("Max 5x", fresh.Plan);
        Assert.Equal("40 分钟前更新 · 来自 Claude 命令行", fresh.StatusSummary);
        Assert.Equal("me@example.com", fresh.Account);
        Assert.Equal("me@example.com", ProviderPulseViewModel.FromReading(fresh, Now).StatusToolTip);

        // Saved resets are live-only: stale data never shows a count, only that there is none to show.
        var stale = Build(snapshot, stale: true, error: "Claude 命令行 45 秒内没有完成，已中止。");
        Assert.Equal("暂无数据", Assert.Single(stale.Usage!.Details!, d => d.Id == "claude-reset-credits").Value);
        Assert.StartsWith("数据已过期 · 40 分钟前更新", stale.StatusSummary);
        Assert.Equal("Claude 命令行 45 秒内没有完成，已中止。", stale.Error);
    }

    [Fact]
    public void BuilderHonorsVisibilitySettings()
    {
        var snapshot = new ClaudeUsageSnapshot
        {
            Source = ClaudeDataSource.OAuth,
            FetchedAt = Now,
            Weekly = new ClaudeRateWindow(10, null),
            ModelWeekly = new ClaudeNamedWindow("claude-weekly-sonnet", "仅 Sonnet", new ClaudeRateWindow(1, null)),
            CloudCredits = new ClaudeCloudCredits(50m, 10m, 40m, null, false)
        };

        var reading = Build(snapshot, settings: new AppSettings { ClaudeShowModelWindows = false, ClaudeShowCredits = false });

        Assert.Empty(reading.Usage!.ExtraLanes);
        Assert.DoesNotContain(reading.Usage.Details!, d => d.Id == "claude-cloud-credits");
    }

    [Fact]
    public void DisplaySettingsThatAreOnShowARowEvenWithoutData()
    {
        var bare = new ClaudeUsageSnapshot { Source = ClaudeDataSource.Cli, FetchedAt = Now, Weekly = new ClaudeRateWindow(1, null) };

        var on = Build(bare).Usage!.Details;
        Assert.Equal(
            ["claude-model-windows", "claude-credits", "claude-reset-credits"],
            on.Select(d => d.Id));
        Assert.All(on, d => Assert.Equal("暂无数据", d.Value));
        Assert.Equal("免费重置额度", on.Single(d => d.Id == "claude-reset-credits").Label);

        var off = Build(bare, settings: new AppSettings
        {
            ClaudeShowModelWindows = false,
            ClaudeShowCredits = false,
            ClaudeShowSubscriptionDates = false,
            ClaudeShowResetCredits = false
        }).Usage!.Details;
        Assert.Empty(off);

        // Plan dates come from claude.ai: only a claude.ai quota shows their row.
        Assert.Contains(Build(bare with { Source = ClaudeDataSource.Web }).Usage!.Details,
            d => d.Id == "claude-subscription" && d.Value == "暂无数据");
        var dated = bare with { Subscription = new ClaudeSubscriptionDates(new ClaudeBillingDate(Now.AddDays(10), true), null) };
        Assert.DoesNotContain(Build(dated).Usage!.Details, d => d.Id == "claude-subscription");
        Assert.Equal("套餐续订", Build(dated with { Source = ClaudeDataSource.Web }).Usage!.Details.Single(d => d.Id == "claude-subscription").Label);

        // A live inventory with every grant expired is a real zero, not missing data.
        var spent = Build(bare with { ResetCredits = new ClaudeResetCredits([Now.AddDays(-1)]) });
        Assert.Equal("可用 0 次", spent.Usage!.Details.Single(d => d.Id == "claude-reset-credits").Value);
    }

    [Fact]
    public void AReadIsReusedForAMinuteFromItsTimestamp()
    {
        var oauth = new ClaudeUsageSnapshot { Source = ClaudeDataSource.OAuth, FetchedAt = Now };

        Assert.True(ClaudeSource.Reusable(oauth, ClaudeSourceMode.Auto, Now.AddSeconds(59)));
        Assert.True(ClaudeSource.Reusable(oauth, ClaudeSourceMode.OAuth, Now.AddSeconds(30)));
        Assert.False(ClaudeSource.Reusable(oauth, ClaudeSourceMode.Auto, Now.AddSeconds(60)));
        // After switching the source, the new one is asked at once.
        Assert.False(ClaudeSource.Reusable(oauth, ClaudeSourceMode.Web, Now.AddSeconds(10)));
        // A timestamp from the future (the clock moved back) never blocks requests.
        Assert.False(ClaudeSource.Reusable(oauth, ClaudeSourceMode.Auto, Now.AddSeconds(-10)));
    }

    [Fact]
    public void WorkspaceRowsFollowTheSettingAtBuildTime()
    {
        var admin = new ClaudeAdminApiClient.AdminSnapshot(1m, 2m, 3m, 0, [], [new ClaudeAdminApiClient.WorkspaceSpend("wrk_a", 3m)], Now);
        ProviderReading Read(bool workspaces) => ClaudeReadingBuilder.Build(new ClaudeReadingBuilder.Inputs(
            null, false, null, null, admin, null, null,
            new AppSettings { ClaudeWorkspaceSpendEnabled = workspaces }, Now));

        Assert.Contains(Read(true).Usage!.Details, d => d.Label == "工作区：wrk_a");
        Assert.DoesNotContain(Read(false).Usage!.Details, d => d.Id.StartsWith("claude-ws"));

        var none = ClaudeReadingBuilder.Build(new ClaudeReadingBuilder.Inputs(
            null, false, null, null, admin with { Workspaces = null }, null, null,
            new AppSettings { ClaudeWorkspaceSpendEnabled = true }, Now));
        Assert.Equal("暂无数据", none.Usage!.Details.Single(d => d.Id == "claude-ws").Value);
    }

    [Fact]
    public void ServiceStatusGetsItsOwnCardNotADetailRow()
    {
        var health = new ServiceHealth("major", Now);
        var reading = Build(new ClaudeUsageSnapshot { Source = ClaudeDataSource.OAuth, FetchedAt = Now, Weekly = new ClaudeRateWindow(1, null) }, health: health);
        Assert.Equal(health, reading.Health);
        Assert.DoesNotContain(reading.Usage!.Details, d => d.Label.Contains("服务"));

        var vm = ProviderPulseViewModel.FromReading(reading, Now);
        Assert.True(vm.HasServiceStatus);
        Assert.Equal("部分服务中断", vm.ServiceStatusText);
        Assert.True(vm.IsServiceCritical);

        var minor = ProviderPulseViewModel.FromReading(reading with { Health = health with { Indicator = "minor" } }, Now);
        Assert.Equal("部分服务降级", minor.ServiceStatusText);
        Assert.False(minor.IsServiceCritical);

        var healthy = ProviderPulseViewModel.FromReading(reading with { Health = health with { Indicator = "none" } }, Now);
        Assert.True(healthy.HasServiceStatus);
        Assert.Equal("服务正常", healthy.ServiceStatusText);
        Assert.True(healthy.IsServiceHealthy);
        Assert.False(healthy.IsServiceCritical);

        // Status check on but not answered yet: the card says so.
        var unknown = ProviderPulseViewModel.FromReading(reading with { Health = null }, Now);
        Assert.True(unknown.HasServiceStatus);
        Assert.Equal("暂无数据", unknown.ServiceStatusText);
        Assert.True(unknown.IsServiceUnknown);

        // Status check off: no card, even with an earlier answer in hand.
        var off = Build(new ClaudeUsageSnapshot { Source = ClaudeDataSource.OAuth, FetchedAt = Now, Weekly = new ClaudeRateWindow(1, null) },
            settings: new AppSettings { ClaudeStatusPageEnabled = false }, health: health);
        Assert.Null(off.Health);
        Assert.False(ProviderPulseViewModel.FromReading(off, Now).HasServiceStatus);

        Assert.Equal("minor", ClaudeStatusPageClient.Parse("""{ "status": { "indicator": "minor", "description": "Minor Service Outage" } }""", Now)!.Indicator);
    }

    [Fact]
    public void WidgetListsSessionWeekThenExtraMetersInChinese()
    {
        var snapshot = new ClaudeUsageSnapshot
        {
            Source = ClaudeDataSource.OAuth,
            FetchedAt = Now,
            Session = new ClaudeRateWindow(30, Now.AddHours(2.5)),
            Weekly = new ClaudeRateWindow(50, null, "重置时间：Dec 5"),
            ModelWeekly = new ClaudeNamedWindow("claude-weekly-sonnet", "仅 Sonnet", new ClaudeRateWindow(10, Now.AddDays(1))),
            ExtraUsage = new ClaudeExtraUsage(5m, 50m, "USD", false)
        };

        var vm = ProviderPulseViewModel.FromReading(Build(snapshot), Now);

        Assert.Equal(["5 小时额度", "每周额度", "仅 Sonnet"], vm.Lanes.Select(l => l.Title));
        var session = vm.Lanes[0];
        Assert.Equal("已用 30%", session.UsageLabel);
        Assert.Equal("2 小时 30 分钟", session.ResetText);
        Assert.Equal("\u221220% · 能撑到重置", session.PaceText);
        Assert.Equal("重置时间：Dec 5", vm.Lanes[1].ResetText);
        Assert.False(vm.Lanes[1].HasPace);
        Assert.Equal("超额用量：$5.00 / $50.00 · 30 天 12 小时后重置", vm.ExtraUsageLabel);
        Assert.True(vm.HasExtraUsageBar);
    }

    [Fact]
    public void NoReadingShowsTheErrorInTheHeaderOnly()
    {
        var reading = ClaudeReadingBuilder.Build(new ClaudeReadingBuilder.Inputs(
            null, false, "未找到 Claude 登录信息，请运行 claude 登录。", null, null, null, null, new AppSettings(), Now));

        var vm = ProviderPulseViewModel.FromReading(reading, Now);

        Assert.Equal("未找到 Claude 登录信息，请运行 claude 登录。", vm.StatusSummary);
        Assert.False(vm.HasError);
        Assert.False(vm.HasQuotas);
    }

    private static ProviderReading Build(
        ClaudeUsageSnapshot snapshot,
        bool stale = false,
        string? error = null,
        AppSettings? settings = null,
        ServiceHealth? health = null)
        => ClaudeReadingBuilder.Build(new ClaudeReadingBuilder.Inputs(
            snapshot, stale, error, null, null, null, health, settings ?? new AppSettings(), Now));
}
