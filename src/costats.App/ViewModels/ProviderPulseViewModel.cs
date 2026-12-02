using costats.Core.Pulse;

namespace costats.App.ViewModels;

/// <summary>What the widget shows for one reading. A new instance is built on every refresh.</summary>
public sealed class ProviderPulseViewModel
{
    public string StatusSummary { get; init; } = "暂无数据";

    /// <summary>The account email, or the whole header line (a long error is cut off) when there is none.</summary>
    public string StatusToolTip { get; init; } = string.Empty;

    public string PlanText { get; init; } = string.Empty;

    /// <summary>The 5-hour session and weekly meters, then model limits, Daily Routines and spend caps.</summary>
    public IReadOnlyList<QuotaLaneViewModel> Lanes { get; init; } = [];

    public bool HasLanes => Lanes.Count > 0;

    /// <summary>Extra usage against its monthly cap, or the prepaid balance.</summary>
    public string ExtraUsageLabel { get; init; } = string.Empty;

    public double ExtraUsageProgress { get; init; }

    public bool HasExtraUsage => ExtraUsageLabel.Length > 0;

    /// <summary>A prepaid balance has no cap, so it gets no bar.</summary>
    public bool HasExtraUsageBar { get; init; }

    public bool HasQuotas => HasLanes || HasExtraUsage;

    // Cost and tokens from local Claude Code transcripts
    public string TodayCostText { get; init; } = "--";

    public string TodayTokensText { get; init; } = "--";

    public string MonthCostText { get; init; } = "--";

    public string MonthTokensText { get; init; } = "--";

    /// <summary>Credits, renewal, Admin API spend, top projects.</summary>
    public IReadOnlyList<DetailRowViewModel> Details { get; init; } = [];

    public bool HasDetails => Details.Count > 0;

    /// <summary>Fetch error shown above data that is still displayed (stale or local-only).</summary>
    public string ErrorText { get; init; } = string.Empty;

    public bool HasError => ErrorText.Length > 0;

    /// <summary>status.claude.com state, shown in the last card whenever the status check is on.</summary>
    public string ServiceStatusText { get; init; } = string.Empty;

    public bool HasServiceStatus { get; init; }

    /// <summary>No answer from status.claude.com yet: drawn in the secondary text color.</summary>
    public bool IsServiceUnknown { get; init; }

    /// <summary>Drawn in the success color; major and critical incidents in the critical color, others in the caution color.</summary>
    public bool IsServiceHealthy { get; init; }

    public bool IsServiceCritical { get; init; }

    public static ProviderPulseViewModel FromReading(ProviderReading reading, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var usage = reading.Usage;
        var consumption = usage?.Consumption;
        var hasCost = consumption is not null
            && (consumption.TodayTokens.TotalConsumed > 0 || consumption.RollingWindowTokens.TotalConsumed > 0);
        var (extraLabel, extraProgress, extraBar) = ExtraUsage(usage?.SpendingBucket, at);

        return new ProviderPulseViewModel
        {
            StatusSummary = reading.StatusSummary,
            StatusToolTip = reading.Account ?? reading.StatusSummary,
            PlanText = reading.Plan ?? string.Empty,
            Lanes = usage is null
                ? []
                : new[] { usage.Session, usage.Week }.OfType<QuotaLane>().Concat(usage.ExtraLanes)
                    .Select(lane => QuotaLaneViewModel.From(lane, at)).ToList(),
            ExtraUsageLabel = extraLabel,
            ExtraUsageProgress = extraProgress,
            HasExtraUsageBar = extraBar,
            TodayCostText = hasCost ? UsageFormatter.FormatCurrency(consumption!.TodayCostUsd) : "--",
            TodayTokensText = hasCost ? UsageFormatter.FormatTokenCount(consumption!.TodayTokens.TotalConsumed) : "--",
            MonthCostText = hasCost ? UsageFormatter.FormatCurrency(consumption!.RollingWindowCostUsd) : "--",
            MonthTokensText = hasCost ? UsageFormatter.FormatTokenCount(consumption!.RollingWindowTokens.TotalConsumed) : "--",
            Details = usage?.Details.Select(DetailRowViewModel.From).ToList() ?? [],
            // Without usage the header line already shows the error.
            ErrorText = usage is not null ? reading.Error ?? string.Empty : string.Empty,
            HasServiceStatus = reading.ShowsServiceStatus,
            ServiceStatusText = reading.Health?.Label ?? "暂无数据",
            IsServiceUnknown = reading.Health is null,
            IsServiceHealthy = reading.Health is { IsHealthy: true },
            IsServiceCritical = reading.Health is { IsCritical: true }
        };
    }

    private static (string Label, double Progress, bool HasBar) ExtraUsage(MonetaryBucket? bucket, DateTimeOffset now)
    {
        var symbol = bucket?.CurrencySymbol;
        return bucket?.Kind switch
        {
            BucketKind.OverageSpend => (
                $"超额用量：{symbol}{bucket.Consumed:F2} / {symbol}{bucket.Ceiling:F2}"
                    + (bucket.CycleEndsAt is { } end ? $" · {UsageFormatter.Until(end, now)}重置" : string.Empty),
                bucket.FillRatio,
                true),
            BucketKind.PrepaidBalance => ($"余额：剩余 {symbol}{bucket.Available:F2}", 0, false),
            _ => (string.Empty, 0, false)
        };
    }
}
