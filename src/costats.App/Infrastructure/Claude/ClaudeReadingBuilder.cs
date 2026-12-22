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

    /// <summary>The price list is read twice a day, so several days without success mean its page changed or is unreachable.</summary>
    private static readonly TimeSpan PricesOutdatedAfter = TimeSpan.FromDays(3);

    public sealed record Inputs(
        ClaudeUsageSnapshot? Snapshot,
        bool SnapshotIsStale,
        string? Error,
        ClaudeCostReport? Cost,
        ClaudeAdminApiClient.AdminSnapshot? Admin,
        string? AdminError,
        ServiceHealth? Health,
        AppSettings Settings,
        DateTimeOffset Now,
        ExchangeRate? Rate = null,
        DateTimeOffset? PricesUpdatedAt = null);

    public static ProviderReading Build(Inputs input)
    {
        var snapshot = input.Snapshot;
        var settings = input.Settings;
        var now = input.Now;
        var money = new MoneyFormat(MoneyFormat.NormalizeCurrency(settings.DisplayCurrency), input.Rate);

        if (snapshot is null && input.Cost is null && input.Admin is null)
        {
            return new ProviderReading(null, null, input.Error ?? "暂无 Claude 用量数据")
            {
                Health = settings.ClaudeStatusPageEnabled ? input.Health : null,
                ShowsServiceStatus = settings.ClaudeStatusPageEnabled,
                Error = input.Error,
                Money = money
            };
        }

        var lanes = new List<QuotaLane>();
        var details = new List<DetailRow>();
        MonetaryBucket? bucket = null;
        // Plan dates come from claude.ai, so they are shown only while the quota comes from claude.ai too.
        var showPlanDates = settings.ClaudeShowSubscriptionDates && snapshot?.Source == ClaudeDataSource.Web;

        if (snapshot is not null)
        {
            if (settings.ClaudeShowModelWindows)
            {
                if (snapshot.ModelWeekly is { } modelWeekly)
                {
                    lanes.Add(Lane(modelWeekly.Id, modelWeekly.Title, modelWeekly.Window, WeekDuration));
                }

                foreach (var window in snapshot.ExtraWindows)
                {
                    lanes.Add(Lane(window.Id, window.Title, window.Window, WeekDuration));
                }
            }

            if (settings.ClaudeShowCredits && snapshot.ExtraUsage is { } extra)
            {
                var reset = ClaudeExtraUsage.NextMonthlyReset(snapshot.FetchedAt);
                if (snapshot.HasQuotaWindow)
                {
                    bucket = MonetaryBucket.ForOverageSpend(extra.Used, extra.Limit, extra.Currency) with
                    {
                        CycleEndsAt = reset
                    };
                }
                else
                {
                    // Spend-only accounts: the monthly cap is the meaningful meter.
                    lanes.Insert(0, new QuotaLane(
                        "claude-extra-usage",
                        extra.IsSpendLimit ? "支出上限" : "超额用量",
                        extra.UsedPercent,
                        reset,
                        reset - reset.AddMonths(-1),
                        Spend: $"{money.Format(extra.Used, extra.Currency)} / {money.Format(extra.Limit, extra.Currency)}"));
                }
            }

            if (settings.ClaudeShowCredits && snapshot.PrepaidBalance is { } balance)
            {
                var currency = snapshot.PrepaidCurrency ?? "USD";
                if (bucket is null && snapshot.ExtraUsage is null)
                {
                    bucket = MonetaryBucket.ForPrepaidBalance(balance, currency);
                }
                else
                {
                    details.Add(new DetailRow("claude-prepaid", "预付余额", money.Format(balance, currency)));
                }
            }

            if (showPlanDates && snapshot.Subscription is { } subscription)
            {
                if (subscription.ExpiresAt is { } expires)
                {
                    details.Add(new DetailRow(
                        "claude-subscription",
                        expires.Date <= now ? "套餐已到期" : "套餐到期",
                        BillingDate(expires),
                        Tone: DetailTone.Warning));
                }
                else if (subscription.RenewsAt is { } renews)
                {
                    details.Add(new DetailRow("claude-subscription", "套餐续订", BillingDate(renews)));
                }
            }
        }

        // A display setting that is on always shows something: without data, its row says so.
        if (settings.ClaudeShowModelWindows && snapshot?.ModelWeekly is null && snapshot?.ExtraWindows is not { Count: > 0 })
        {
            details.Insert(0, NoData("claude-model-windows", "各别限额"));
        }

        if (settings.ClaudeShowCredits
            && snapshot is not { ExtraUsage: not null } and not { PrepaidBalance: not null } and not { CloudCredits: not null })
        {
            details.Add(NoData("claude-credits", "超额用量和余额"));
        }

        if (showPlanDates && !details.Any(d => d.Id == "claude-subscription"))
        {
            details.Add(NoData("claude-subscription", "套餐续订和到期时间"));
        }

        if (settings.ClaudeShowResetCredits)
        {
            details.Add(ResetCreditsRow(input.SnapshotIsStale ? null : snapshot?.ResetCredits, now));
        }

        if (settings.ClaudeShowCredits && snapshot?.CloudCredits is { } cloud)
        {
            details.Add(CloudCreditsRow(cloud, money, now));
        }

        if (input.Admin is { } admin)
        {
            details.Add(new DetailRow("claude-admin-today", "今日 API 支出", money.FormatUsd(admin.TodayUsd)));
            details.Add(new DetailRow("claude-admin-7d", "近 7 天 API 支出", money.FormatUsd(admin.Last7DaysUsd)));
            details.Add(new DetailRow(
                "claude-admin-30d",
                "近 30 天 API 支出",
                money.FormatUsd(admin.Last30DaysUsd),
                admin.Last30DaysTokens > 0 ? $"{UsageFormatter.FormatTokenCount(admin.Last30DaysTokens)} token" : null));
            if (settings.ClaudeWorkspaceSpendEnabled)
            {
                foreach (var workspace in admin.Workspaces?.Take(5) ?? [])
                {
                    details.Add(new DetailRow($"claude-ws-{workspace.Name}", $"工作区：{workspace.Name}", money.FormatUsd(workspace.CostUsd), "近 30 天"));
                }

                if (admin.Workspaces is not { Count: > 0 })
                {
                    details.Add(NoData("claude-ws", "按工作区显示支出"));
                }
            }
        }
        else if (input.AdminError is { } adminError)
        {
            details.Add(new DetailRow("claude-admin-error", "管理 API", adminError, Tone: DetailTone.Warning));
        }

        if (input.Cost is { } cost)
        {
            foreach (var project in cost.Projects.Where(p => p.CostUsd > 0 || p.Tokens > 0).Take(3))
            {
                details.Add(new DetailRow(
                    $"claude-project-{project.Project}",
                    project.Project,
                    money.FormatUsd(project.CostUsd),
                    $"{project.Conversations} 个对话 · {UsageFormatter.FormatTokenCount(project.Tokens)} token · 近 30 天",
                    Tone: DetailTone.Muted));
            }

            if (cost.UnpricedTokens > 0)
            {
                details.Add(new DetailRow(
                    "claude-unpriced",
                    "未定价模型",
                    string.Join(", ", cost.UnpricedModels.Take(3)),
                    $"{UsageFormatter.FormatTokenCount(cost.UnpricedTokens)} token 未计入费用",
                    Tone: DetailTone.Muted));
            }

            if (input.PricesUpdatedAt is { } pricesAt && now - pricesAt > PricesOutdatedAfter)
            {
                details.Add(new DetailRow(
                    "claude-prices-outdated",
                    "模型价格",
                    $"{(int)(now - pricesAt).TotalDays} 天未更新",
                    "费用按上次获取的价格计算",
                    Tone: DetailTone.Muted));
            }
        }

        var usage = new UsagePulse(
            Session: snapshot?.Session is { } session ? Lane("claude-session", "5 小时额度", session, SessionDuration) : null,
            Week: snapshot?.Weekly is { } weekly ? Lane("claude-weekly", "每周额度", weekly, WeekDuration) : null,
            ExtraLanes: lanes,
            SpendingBucket: bucket,
            Consumption: input.Cost?.Digest,
            Details: details);

        return new ProviderReading(
            usage,
            snapshot?.Plan ?? (input.Admin is not null && snapshot is null ? "API" : null),
            Summary(input))
        {
            Health = settings.ClaudeStatusPageEnabled ? input.Health : null,
            ShowsServiceStatus = settings.ClaudeStatusPageEnabled,
            Error = input.Error,
            Account = snapshot?.Email is { Length: > 0 } email ? email : null,
            Money = money,
            PricesUpdatedAt = input.PricesUpdatedAt
        };
    }

    /// <summary>Where the quota came from, for the header line.</summary>
    public static string SourceLabel(ClaudeDataSource source) => source switch
    {
        ClaudeDataSource.OAuth => "Claude Code 登录",
        ClaudeDataSource.Web => "claude.ai 网页",
        _ => "Claude 命令行"
    };

    private static string Summary(Inputs input)
    {
        if (input.Snapshot is { } snapshot)
        {
            // The email is left out so the line fits; the widget shows it as the line's tooltip.
            var updated = $"{UsageFormatter.FormatRelativeTime(snapshot.FetchedAt, input.Now)}更新 · 来自 {SourceLabel(snapshot.Source)}";
            return input.SnapshotIsStale ? $"数据已过期 · {updated}" : updated;
        }

        if (input.Error is { } error)
        {
            return error;
        }

        return input.Admin is not null ? "管理 API 支出" : "仅本地用量";
    }

    private static DetailRow NoData(string id, string label) => new(id, label, "暂无数据", Tone: DetailTone.Muted);

    /// <summary>
    /// Saved reset credits. A live inventory with nothing left reads "可用 0 次"; no inventory at all (stale data,
    /// a source that does not report it, or an ineligible account) reads "暂无数据".
    /// </summary>
    private static DetailRow ResetCreditsRow(ClaudeResetCredits? resets, DateTimeOffset now)
    {
        if (resets is null)
        {
            return NoData("claude-reset-credits", "免费重置额度");
        }

        var available = resets.Expirations.Where(e => e is null || e > now).ToList();
        var next = available.FirstOrDefault(e => e.HasValue);
        return new DetailRow(
            "claude-reset-credits",
            "免费重置额度",
            $"可用 {available.Count} 次",
            next is { } n ? $"最早一次 {UsageFormatter.Until(n, now)}过期" : null,
            Tone: available.Count > 0 ? DetailTone.Normal : DetailTone.Muted);
    }

    private static QuotaLane Lane(string id, string title, ClaudeRateWindow window, TimeSpan duration)
        => new(id, title, window.UsedPercent, window.ResetsAt, duration, window.ResetDescription);

    private static DetailRow CloudCreditsRow(ClaudeCloudCredits cloud, MoneyFormat money, DateTimeOffset now)
    {
        var expired = cloud.ExpiresAt is { } e && e <= now;
        var expiry = cloud.ExpiresAt is { } at
            ? $"{UsageFormatter.FormatDate(at.ToLocalTime(), withTime: true)} {(expired ? "已过期" : "到期")}"
            : null;

        if (expired)
        {
            return new DetailRow("claude-cloud-credits", "云服务额度", "已过期", expiry, Tone: DetailTone.Muted);
        }

        if (cloud.IsLocked)
        {
            return new DetailRow("claude-cloud-credits", "云服务额度", "不可用", expiry, Tone: DetailTone.Muted);
        }

        var progress = cloud.LimitDollars > 0 ? (double)(cloud.UsedDollars / cloud.LimitDollars) : 0;
        return new DetailRow(
            "claude-cloud-credits",
            "云服务额度",
            $"剩余 {money.FormatUsd(cloud.RemainingDollars)} / {money.FormatUsd(cloud.LimitDollars)}",
            expiry,
            Math.Clamp(progress, 0, 1));
    }

    /// <summary>A date-only value is a calendar day in UTC; a timestamp is shown in local time.</summary>
    private static string BillingDate(ClaudeBillingDate date)
        => date.IsDateOnly
            ? UsageFormatter.FormatDate(date.Date.ToUniversalTime(), withTime: false)
            : UsageFormatter.FormatDate(date.Date.ToLocalTime(), withTime: true);
}
