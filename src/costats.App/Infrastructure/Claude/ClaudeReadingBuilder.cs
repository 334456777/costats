using System.Globalization;
using costats.Application.Settings;
using costats.Core.Pulse;

namespace costats.Infrastructure.Claude;

/// <summary>
/// Maps a Claude snapshot plus local cost/Admin/status data into the widget's provider reading.
/// Pure and deterministic for a given <c>now</c>, so it is unit-testable.
/// </summary>
public static class ClaudeReadingBuilder
{
    public static readonly TimeSpan SessionDuration = TimeSpan.FromHours(5);
    public static readonly TimeSpan WeekDuration = TimeSpan.FromDays(7);
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    public sealed record Inputs(
        string ProviderId,
        string DisplayName,
        ClaudeUsageSnapshot? Snapshot,
        bool SnapshotIsStale,
        string? Error,
        ClaudeCostReport? Cost,
        ClaudeAdminApiClient.AdminSnapshot? Admin,
        string? AdminError,
        ServiceHealth? Health,
        AppSettings Settings,
        DateTimeOffset Now);

    public static ProviderReading Build(Inputs input)
    {
        var snapshot = input.Snapshot;
        var settings = input.Settings;
        var now = input.Now;

        if (snapshot is null && input.Cost is null && input.Admin is null)
        {
            return new ProviderReading(
                Usage: null,
                Identity: null,
                StatusSummary: input.Error ?? "No Claude usage data available",
                CapturedAt: now,
                Confidence: ReadingConfidence.Low,
                Source: ReadingSource.Unknown)
            {
                Health = input.Health,
                Error = input.Error
            };
        }

        var lanes = new List<QuotaLane>();
        var details = new List<DetailRow>();
        MonetaryBucket? bucket = null;

        if (snapshot is not null)
        {
            if (settings.ClaudeShowModelWindows)
            {
                if (snapshot.ModelWeekly is { } modelWeekly)
                {
                    lanes.Add(Lane(modelWeekly, WeekDuration));
                }

                foreach (var window in snapshot.ExtraWindows)
                {
                    lanes.Add(Lane(window, WeekDuration));
                }
            }

            if (settings.ClaudeShowCredits && snapshot.ExtraUsage is { } extra)
            {
                var reset = ClaudeExtraUsage.NextMonthlyReset(snapshot.FetchedAt);
                if (snapshot.HasQuotaWindow)
                {
                    bucket = MonetaryBucket.ForOverageSpend(extra.Used, extra.Limit, CurrencySymbol(extra.Currency)) with
                    {
                        CycleEndsAt = reset
                    };
                }
                else
                {
                    // Spend-only accounts: the monthly cap is the meaningful meter.
                    var monthStart = reset.AddMonths(-1);
                    lanes.Insert(0, new QuotaLane(
                        "claude-extra-usage",
                        extra.IsSpendLimit ? "Spend limit" : "Extra usage",
                        extra.UsedPercent,
                        reset,
                        reset - monthStart,
                        $"{Money(extra.Used, extra.Currency)} / {Money(extra.Limit, extra.Currency)}"));
                }
            }

            if (settings.ClaudeShowCredits && snapshot.PrepaidBalance is { } balance)
            {
                var currency = snapshot.PrepaidCurrency ?? "USD";
                if (bucket is null && snapshot.ExtraUsage is null)
                {
                    bucket = MonetaryBucket.ForPrepaidBalance(balance, CurrencySymbol(currency));
                }
                else
                {
                    details.Add(new DetailRow("claude-prepaid", "Credits", Money(balance, currency)));
                }
            }

            if (settings.ClaudeShowSubscriptionDates && snapshot.Subscription is { } subscription)
            {
                if (subscription.ExpiresAt is { } expires)
                {
                    details.Add(new DetailRow(
                        "claude-subscription",
                        expires.Date <= now ? "Plan expired" : "Plan expires",
                        BillingDate(expires),
                        Tone: DetailTone.Warning));
                }
                else if (subscription.RenewsAt is { } renews)
                {
                    details.Add(new DetailRow("claude-subscription", "Plan renews", BillingDate(renews)));
                }
            }

            if (settings.ClaudeShowResetCredits && !input.SnapshotIsStale && snapshot.ResetCredits is { Count: > 0 } resets)
            {
                var available = resets.Expirations.Where(e => e is null || e > now).ToList();
                if (available.Count > 0)
                {
                    var next = available.FirstOrDefault(e => e.HasValue);
                    details.Add(new DetailRow(
                        "claude-reset-credits",
                        "Limit Reset Credits",
                        available.Count == 1 ? "1 available" : $"{available.Count} available",
                        next is { } n ? $"Next expires {UsageFormatter.ResetCountdown(n, now)}" : null));
                }
            }

            if (settings.ClaudeShowCredits && snapshot.CloudCredits is { } cloud)
            {
                details.Add(CloudCreditsRow(cloud, now));
            }

            if (snapshot.Notice is { } notice)
            {
                details.Add(new DetailRow("claude-notice", "Note", notice, Tone: DetailTone.Muted));
            }
        }

        if (input.Admin is { } admin)
        {
            details.Add(new DetailRow("claude-admin-today", "API spend today", UsageFormatter.FormatCurrency(admin.TodayUsd)));
            details.Add(new DetailRow("claude-admin-7d", "API spend · 7d", UsageFormatter.FormatCurrency(admin.Last7DaysUsd)));
            details.Add(new DetailRow(
                "claude-admin-30d",
                "API spend · 30d",
                UsageFormatter.FormatCurrency(admin.Last30DaysUsd),
                admin.Last30DaysTokens > 0 ? $"{UsageFormatter.FormatTokenCount(admin.Last30DaysTokens)} tokens" : null));
            foreach (var workspace in admin.Workspaces?.Take(5) ?? [])
            {
                details.Add(new DetailRow($"claude-ws-{workspace.Name}", $"Workspace {workspace.Name}", UsageFormatter.FormatCurrency(workspace.CostUsd), "30d"));
            }
        }
        else if (input.AdminError is { } adminError)
        {
            details.Add(new DetailRow("claude-admin-error", "Admin API", adminError, Tone: DetailTone.Warning));
        }

        if (input.Cost is { } cost)
        {
            foreach (var project in cost.Projects.Where(p => p.CostUsd > 0 || p.Tokens > 0).Take(3))
            {
                details.Add(new DetailRow(
                    $"claude-project-{project.Project}",
                    project.Project,
                    UsageFormatter.FormatCurrency(project.CostUsd),
                    $"{project.Conversations} chat{(project.Conversations == 1 ? "" : "s")} · {UsageFormatter.FormatTokenCount(project.Tokens)} tokens · 30d",
                    Tone: DetailTone.Muted));
            }

            if (cost.UnpricedTokens > 0)
            {
                details.Add(new DetailRow(
                    "claude-unpriced",
                    "Unpriced models",
                    string.Join(", ", cost.UnpricedModels.Take(3)),
                    $"{UsageFormatter.FormatTokenCount(cost.UnpricedTokens)} tokens excluded from cost",
                    Tone: DetailTone.Muted));
            }
        }

        if (input.Health is { IsDegraded: true } health)
        {
            details.Insert(0, new DetailRow(
                "claude-status",
                "Claude status",
                string.IsNullOrEmpty(health.Description) ? health.Indicator : health.Description,
                ClaudeStatusPageClient.StatusPageUrl,
                Tone: health.Indicator is "major" or "critical" ? DetailTone.Critical : DetailTone.Warning));
        }

        var session = snapshot?.Session;
        var weekly = snapshot?.Weekly;
        var usage = new UsagePulse(
            ProviderId: input.ProviderId,
            CapturedAt: snapshot?.FetchedAt ?? input.Cost?.Digest.ComputedAt ?? now,
            SessionUsed: session is null ? null : (long)Math.Round(session.UsedPercent),
            SessionLimit: session is null ? null : 100,
            WeekUsed: weekly is null ? null : (long)Math.Round(weekly.UsedPercent),
            WeekLimit: weekly is null ? null : 100,
            SpendingBucket: bucket,
            Consumption: input.Cost?.Digest,
            SessionWindow: session is null ? null : new QuotaWindow(SessionDuration, session.ResetsAt),
            WeekWindow: weekly is null ? null : new QuotaWindow(WeekDuration, weekly.ResetsAt),
            ExtraLanes: lanes,
            Details: details)
        {
            SessionPercent = session?.UsedPercent,
            WeekPercent = weekly?.UsedPercent
        };

        var identity = new IdentityCard(
            input.ProviderId,
            input.DisplayName,
            snapshot?.Email,
            snapshot?.Organization,
            snapshot?.Plan ?? (input.Admin is not null && snapshot is null ? "API" : null),
            snapshot is null ? (input.Admin is not null ? "Admin API" : null) : SourceLabel(snapshot.Source));

        return new ProviderReading(
            Usage: usage,
            Identity: identity,
            StatusSummary: Summary(input),
            CapturedAt: usage.CapturedAt,
            Confidence: snapshot is null ? ReadingConfidence.Medium : input.SnapshotIsStale ? ReadingConfidence.Medium : ReadingConfidence.High,
            Source: snapshot?.Source switch
            {
                ClaudeDataSource.OAuth => ReadingSource.Api,
                ClaudeDataSource.Web => ReadingSource.Cookie,
                ClaudeDataSource.Cli => ReadingSource.Cli,
                _ => ReadingSource.LocalLog
            })
        {
            Health = input.Health,
            Error = input.Error
        };
    }

    public static string SourceLabel(ClaudeDataSource source) => source switch
    {
        ClaudeDataSource.OAuth => "OAuth",
        ClaudeDataSource.Web => "Web",
        _ => "CLI"
    };

    private static string Summary(Inputs input)
    {
        var now = input.Now;
        if (input.Snapshot is { } snapshot)
        {
            var who = snapshot.Email is { Length: > 0 } email ? $" · {email}" : string.Empty;
            return input.SnapshotIsStale
                ? $"Stale · updated {UsageFormatter.FormatRelativeTime(snapshot.FetchedAt, now)} via {SourceLabel(snapshot.Source)}{who}"
                : $"Updated {UsageFormatter.FormatRelativeTime(snapshot.FetchedAt, now)} via {SourceLabel(snapshot.Source)}{who}";
        }

        if (input.Error is { } error)
        {
            return error;
        }

        return input.Admin is not null ? "Admin API spend" : "Local usage only";
    }

    private static QuotaLane Lane(ClaudeNamedWindow window, TimeSpan duration)
        => new(window.Id, window.Title, window.Window.UsedPercent, window.Window.ResetsAt, duration, window.Window.ResetDescription);

    private static DetailRow CloudCreditsRow(ClaudeCloudCredits cloud, DateTimeOffset now)
    {
        var expired = cloud.ExpiresAt is { } e && e <= now;
        var expiry = cloud.ExpiresAt is { } at
            ? $"{(expired ? "Expired" : "Expires")} {at.ToUniversalTime().ToString("MMM d, yyyy HH:mm 'UTC'", Us)}"
            : null;

        if (expired)
        {
            return new DetailRow("claude-cloud-credits", "Cloud credits", "Expired", expiry, Tone: DetailTone.Muted);
        }

        if (cloud.IsLocked)
        {
            return new DetailRow("claude-cloud-credits", "Cloud credits", "Unavailable", expiry, Tone: DetailTone.Muted);
        }

        var progress = cloud.LimitDollars > 0 ? (double)(cloud.UsedDollars / cloud.LimitDollars) : 0;
        return new DetailRow(
            "claude-cloud-credits",
            "Cloud credits",
            $"{UsageFormatter.FormatCurrency(cloud.RemainingDollars)} of {UsageFormatter.FormatCurrency(cloud.LimitDollars)} left",
            expiry,
            Math.Clamp(progress, 0, 1));
    }

    private static string BillingDate(ClaudeBillingDate date)
        => date.IsDateOnly
            ? date.Date.UtcDateTime.ToString("MMM d, yyyy", Us)
            : date.Date.ToLocalTime().ToString("MMM d, yyyy h:mm tt", Us);

    private static string Money(decimal amount, string currency)
        => currency.Equals("USD", StringComparison.OrdinalIgnoreCase)
            ? UsageFormatter.FormatCurrency(amount)
            : $"{amount.ToString("N2", Us)} {currency.ToUpperInvariant()}";

    private static string CurrencySymbol(string currency) => currency.ToUpperInvariant() switch
    {
        "USD" => "$",
        "EUR" => "€",
        "GBP" => "£",
        "JPY" => "¥",
        _ => currency.ToUpperInvariant() + " "
    };
}
