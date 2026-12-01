namespace costats.Infrastructure.Claude;

public enum ClaudeDataSource
{
    OAuth,
    Web,
    Cli
}

/// <summary>Which live source the user asked for (Settings → Claude → Usage source).</summary>
public enum ClaudeSourceMode
{
    Auto,
    OAuth,
    Web,
    Cli
}

/// <summary>A utilization window reported by Claude (0-100 percent used).</summary>
public sealed record ClaudeRateWindow(double UsedPercent, DateTimeOffset? ResetsAt, string? ResetDescription = null);

/// <summary>A window beyond session/weekly, e.g. "Fable only" or "Daily Routines".</summary>
public sealed record ClaudeNamedWindow(string Id, string Title, ClaudeRateWindow Window);

/// <summary>
/// Extra usage ("overage") monthly spend and cap, already converted from cents to currency units.
/// </summary>
public sealed record ClaudeExtraUsage(decimal Used, decimal Limit, string Currency, bool IsSpendLimit)
{
    public double UsedPercent => Limit > 0 ? (double)Math.Clamp(Used / Limit * 100m, 0m, 100m) : 0;

    /// <summary>
    /// Claude does not report the cap reset; Anthropic's spend limits roll over at
    /// midnight UTC on the first day of the next calendar month.
    /// </summary>
    public static DateTimeOffset NextMonthlyReset(DateTimeOffset observedAt)
    {
        var utc = observedAt.ToUniversalTime();
        var firstOfMonth = new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero);
        return firstOfMonth.AddMonths(1);
    }
}

/// <summary>Promotional cloud-session credit ("iguana_necktie"). Amounts are USD dollars.</summary>
public sealed record ClaudeCloudCredits(
    decimal LimitDollars,
    decimal UsedDollars,
    decimal RemainingDollars,
    DateTimeOffset? ExpiresAt,
    bool IsLocked);

/// <summary>
/// Saved "Reset for free" limit resets ("cedar_ember"), one entry per available reset,
/// sorted by expiry (resets without an expiry last).
/// </summary>
public sealed record ClaudeResetCredits(IReadOnlyList<DateTimeOffset?> Expirations)
{
    public int Count => Expirations.Count;
    public DateTimeOffset? NextExpiry => Expirations.FirstOrDefault(e => e.HasValue);
}

public sealed record ClaudeBillingDate(DateTimeOffset Date, bool IsDateOnly);

/// <summary>Plan renewal or scheduled expiry from claude.ai subscription_details.</summary>
public sealed record ClaudeSubscriptionDates(ClaudeBillingDate? RenewsAt, ClaudeBillingDate? ExpiresAt);

/// <summary>
/// Normalized Claude quota snapshot, independent of which source produced it.
/// </summary>
public sealed record ClaudeUsageSnapshot
{
    public required ClaudeDataSource Source { get; init; }
    public required DateTimeOffset FetchedAt { get; init; }

    public ClaudeRateWindow? Session { get; init; }
    public ClaudeRateWindow? Weekly { get; init; }

    /// <summary>Legacy model weekly window (seven_day_sonnet / seven_day_opus).</summary>
    public ClaudeNamedWindow? ModelWeekly { get; init; }

    /// <summary>Model-scoped weekly limits followed by Daily Routines.</summary>
    public IReadOnlyList<ClaudeNamedWindow> ExtraWindows { get; init; } = [];

    public ClaudeExtraUsage? ExtraUsage { get; init; }
    public decimal? PrepaidBalance { get; init; }
    public string? PrepaidCurrency { get; init; }
    public ClaudeResetCredits? ResetCredits { get; init; }
    public ClaudeCloudCredits? CloudCredits { get; init; }
    public ClaudeSubscriptionDates? Subscription { get; init; }

    public string? Email { get; init; }
    public string? Organization { get; init; }
    public string? Plan { get; init; }

    /// <summary>Informational notice from the source (e.g. CLI "Per-model breakdown unavailable").</summary>
    public string? Notice { get; init; }

    public bool HasQuotaWindow =>
        Session is not null || Weekly is not null || ModelWeekly is not null || ExtraWindows.Count > 0;
}

public enum ClaudeFetchErrorKind
{
    NotConfigured,
    Unauthorized,
    MissingScope,
    RateLimited,
    CloudflareChallenge,
    Network,
    Server,
    InvalidResponse,
    CliMissing,
    CliFailed,
    QuotaUnavailable
}

/// <summary>A classified Claude fetch failure with a user-facing message.</summary>
public sealed class ClaudeFetchException : Exception
{
    public ClaudeFetchException(ClaudeFetchErrorKind kind, string message, Exception? inner = null, DateTimeOffset? retryAfter = null)
        : base(message, inner)
    {
        Kind = kind;
        RetryAfter = retryAfter;
    }

    public ClaudeFetchErrorKind Kind { get; }
    public DateTimeOffset? RetryAfter { get; }

    /// <summary>HTTP status of the rejected request, when the failure came from a response.</summary>
    public int? HttpStatus { get; init; }
}
