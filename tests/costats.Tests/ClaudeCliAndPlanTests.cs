using costats.Infrastructure.Claude;

namespace costats.Tests;

public class ClaudeCliAndPlanTests
{
    private static readonly TimeZoneInfo Tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

    // Captured from `claude /usage` (Claude Code 2.1.332, stdin closed) on Windows.
    private const string PlainUsage = """
    You are currently using your subscription to power your Claude Code usage

    Current session: 2% used · resets Dec 2, 4am (Asia/Tokyo)
    Current week (all models): 45% used · resets Dec 7, 3am (Asia/Tokyo)
    Current week (Fable): 0% used · resets Dec 7, 3am (Asia/Tokyo)

    What's contributing to your usage?
    Approximate · sessions on this machine only · shares overlap

    Last 24h · 1901 requests · 11 sessions
      96%  Review sessions active over many hours · whole sessions with requests in 8 or more separate hours
      91%  Start fresh when you switch tasks · run /clear
      Top subagents: weflow-pr-worker 55%
    """;

    [Fact]
    public void ParsesPlainUsageAndIgnoresInsights()
    {
        var now = new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero); // Dec 2, 00:00 in Tokyo
        var snapshot = ClaudeCliUsageParser.Parse(PlainUsage, now);

        Assert.Equal(ClaudeDataSource.Cli, snapshot.Source);
        Assert.Equal(2, snapshot.Session!.UsedPercent);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 19, 0, 0, TimeSpan.Zero), snapshot.Session.ResetsAt);
        Assert.Equal(45, snapshot.Weekly!.UsedPercent);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 18, 0, 0, TimeSpan.Zero), snapshot.Weekly.ResetsAt);

        var fable = Assert.Single(snapshot.ExtraWindows);
        Assert.Equal("仅 Fable", fable.Title);
        Assert.Equal("claude-weekly-scoped-fable", fable.Id);
        Assert.Equal(0, fable.Window.UsedPercent);
        Assert.Null(snapshot.ModelWeekly);
    }

    [Fact]
    public void ParsesPanelLayoutWithPercentLeft()
    {
        const string panel = "\u001b[2J Current session\r\n 93% left\r\n Dec 23 at 4:00PM\r\n Current week (all models)\r\n 79% left\r\n Dec 29 at 11:00PM\r\n Current week (Sonnet only)\r\n 100% left\r\n";
        var now = new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);
        var snapshot = ClaudeCliUsageParser.Parse(panel, now, Tokyo);

        Assert.Equal(7, snapshot.Session!.UsedPercent);
        Assert.Equal(new DateTimeOffset(2026, 12, 23, 7, 0, 0, TimeSpan.Zero), snapshot.Session.ResetsAt);
        Assert.Equal(21, snapshot.Weekly!.UsedPercent);
        Assert.Equal("仅 Sonnet", snapshot.ModelWeekly!.Title);
        Assert.Equal(0, snapshot.ModelWeekly.Window.UsedPercent);
    }

    [Fact]
    public void SurfacesCliErrors()
    {
        var ex = Assert.Throws<ClaudeFetchException>(() => ClaudeCliUsageParser.Parse("Failed to load usage data: 401", DateTimeOffset.UtcNow));
        Assert.Equal(ClaudeFetchErrorKind.CliFailed, ex.Kind);
        Assert.Equal("Claude 命令行无法加载用量数据。", ex.Message);

        var expired = Assert.Throws<ClaudeFetchException>(() => ClaudeCliUsageParser.Parse("OAuth token has expired. Please run /login", DateTimeOffset.UtcNow));
        Assert.Equal("Claude Code 登录已过期，请运行 claude 并执行 /login 重新登录。", expired.Message);
    }

    [Fact]
    public void SubscriptionNoticeOnlyIsQuotaUnavailable()
    {
        var ex = Assert.Throws<ClaudeFetchException>(() =>
            ClaudeCliUsageParser.Parse("Your organization manages billing for this subscription.", DateTimeOffset.UtcNow));
        Assert.Equal(ClaudeFetchErrorKind.QuotaUnavailable, ex.Kind);
    }

    [Fact]
    public void ModelBreakdownNoticeIsKept()
    {
        var snapshot = ClaudeCliUsageParser.Parse(
            "Current session: 10% used\nCurrent week (all models): 20% used\nPer-model breakdown unavailable",
            DateTimeOffset.UtcNow);
        Assert.Equal("暂无按模型细分的额度", snapshot.Notice);
    }

    [Theory]
    [InlineData("Jan 3, 4am (Asia/Tokyo)", "2027-01-02T19:00:00Z")] // rolls into next year
    [InlineData("4am (Asia/Tokyo)", "2026-12-28T19:00:00Z")]        // time only: next occurrence
    [InlineData("in 3h 15m", "2026-12-28T03:15:00Z")]
    public void ParsesResetDescriptions(string text, string expected)
    {
        var now = new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), ClaudeCliUsageParser.ParseResetDate(text, now));
    }

    [Fact]
    public void ParsesAuthStatusIdentity()
    {
        var (email, org, plan) = ClaudeCliUsageParser.ParseAuthStatus("""
        { "loggedIn": true, "authMethod": "claude.ai", "email": "a@example.com", "orgName": "Org", "subscriptionType": "max", "planTier": "max_5x" }
        """);
        Assert.Equal("a@example.com", email);
        Assert.Equal("Org", org);
        Assert.Equal("Max 5x", plan);
    }

    [Fact]
    public void ProbeSlugMatchesClaudeCodeProjectNaming()
    {
        Assert.Equal(
            "C--Users-me-AppData-Local-costats-costats-claude-probe",
            ClaudeCliRunner.ProjectSlug(@"C:\Users\me\AppData\Local\costats\costats-claude-probe"));
    }

    [Theory]
    [InlineData("max", null, "Max")]
    [InlineData(null, "default_claude_max_5x", "Max 5x")]
    [InlineData("pro", "default_claude_max_20x", "Pro")]
    [InlineData("claude_team", null, "Team")]
    [InlineData(null, null, null)]
    [InlineData("free", "default", null)]
    public void InfersOAuthPlan(string? subscription, string? tier, string? expected)
    {
        Assert.Equal(expected, ClaudePlan.FromOAuth(subscription, tier));
    }

    [Fact]
    public void InfersWebPlanAndTeamSeats()
    {
        Assert.Equal("Pro", ClaudePlan.FromWebAccount("default_claude_ai", "stripe_subscription", null));
        Assert.Equal("Team 高级版", ClaudePlan.FromWebAccount("default_claude_team", null, "team_tier_1"));
        Assert.Equal("Max 20x", ClaudePlan.FromWebAccount("default_claude_max_20x", null, null));
    }

    [Fact]
    public void CredentialsWithOnlyMcpStateAreAConfigurationError()
    {
        var ex = Assert.Throws<ClaudeFetchException>(() => ClaudeConfigPaths.ParseCredentials("""{ "mcpOAuth": { "x": {} } }"""));
        Assert.Equal(ClaudeFetchErrorKind.NotConfigured, ex.Kind);
    }

    [Fact]
    public void ParsesCredentialsAndScopes()
    {
        var creds = ClaudeConfigPaths.ParseCredentials("""
        { "claudeAiOauth": { "accessToken": "tok", "refreshToken": "r", "expiresAt": 1798761600000,
          "scopes": ["user:inference"], "subscriptionType": "max", "rateLimitTier": "default_claude_max_5x" } }
        """)!;
        Assert.False(creds.HasProfileScope);
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), creds.ExpiresAt);
        Assert.Equal(16, creds.Fingerprint.Length);
    }
}
