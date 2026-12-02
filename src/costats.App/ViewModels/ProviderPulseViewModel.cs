using CommunityToolkit.Mvvm.ComponentModel;
using costats.Core.Pulse;

namespace costats.App.ViewModels;

public sealed partial class ProviderPulseViewModel : ObservableObject
{
    [ObservableProperty]
    private string providerId = string.Empty;

    [ObservableProperty]
    private string displayName = string.Empty;

    [ObservableProperty]
    private string statusSummary = "No data";

    [ObservableProperty]
    private string planText = string.Empty;

    // Session metrics
    [ObservableProperty]
    private double sessionProgress;

    [ObservableProperty]
    private string sessionUsageLabel = "--";

    [ObservableProperty]
    private string sessionResetText = string.Empty;

    [ObservableProperty]
    private string sessionPaceText = string.Empty;

    // Expected share of the window used by now (0–1); NaN when there is no pace.
    [ObservableProperty]
    private double sessionPaceProgress = double.NaN;

    [ObservableProperty]
    private string sessionPaceTone = PaceStyle.Neutral;

    // Weekly metrics
    [ObservableProperty]
    private double weekProgress;

    [ObservableProperty]
    private string weekUsageLabel = "--";

    [ObservableProperty]
    private string weekResetText = string.Empty;

    [ObservableProperty]
    private string weekPaceText = string.Empty;

    [ObservableProperty]
    private double weekPaceProgress = double.NaN;

    [ObservableProperty]
    private string weekPaceTone = PaceStyle.Neutral;

    // Extra usage / Credits
    [ObservableProperty]
    private string extraUsageLabel = "--";

    [ObservableProperty]
    private double extraUsageProgress;

    [ObservableProperty]
    private bool hasExtraUsage;

    // Cost tracking
    [ObservableProperty]
    private string todayCostText = "--";

    [ObservableProperty]
    private string monthCostText = "--";

    [ObservableProperty]
    private bool hasCostData;

    // Token tracking
    [ObservableProperty]
    private string todayTokensText = "--";

    [ObservableProperty]
    private string monthTokensText = "--";

    // Visibility of the primary meters. Claude can omit the 5-hour session window
    // (weekly-only plans) and the weekly window (spend-only accounts).
    [ObservableProperty]
    private bool hasSession = true;

    [ObservableProperty]
    private bool hasWeek = true;

    // Additional meters (model-scoped weekly, Daily Routines, monthly spend cap)
    [ObservableProperty]
    private IReadOnlyList<QuotaLaneViewModel> extraLanes = [];

    [ObservableProperty]
    private bool hasExtraLanes;

    // Detail rows (reset credits, cloud credits, renewal, Admin API spend, projects)
    [ObservableProperty]
    private IReadOnlyList<DetailRowViewModel> details = [];

    [ObservableProperty]
    private bool hasDetails;

    // Fetch error shown alongside (possibly stale) data
    [ObservableProperty]
    private string errorText = string.Empty;

    [ObservableProperty]
    private bool hasError;

    // status.claude.com incident, shown in the widget's last card while the service is degraded
    [ObservableProperty]
    private string serviceStatusText = string.Empty;

    /// <summary>"Warning", or "Critical" for major and critical incidents.</summary>
    [ObservableProperty]
    private string serviceStatusTone = "Warning";

    [ObservableProperty]
    private bool hasServiceIssue;

    public static ProviderPulseViewModel FromReading(ProviderReading reading, string providerId, string displayNameFallback)
    {
        var vm = new ProviderPulseViewModel
        {
            // Falls back to the source's id when a reading carries no usage (e.g. every Claude source failed).
            ProviderId = reading.Usage?.ProviderId ?? providerId,
            DisplayName = displayNameFallback,
            StatusSummary = FormatStatusSummary(reading),
            PlanText = reading.Identity?.Plan ?? string.Empty
        };

        PopulateSessionMetrics(vm, reading);
        PopulateWeekMetrics(vm, reading);
        PopulateExtraUsage(vm, reading);
        PopulateCostData(vm, reading);
        PopulateExtras(vm, reading);

        return vm;
    }

    private static void PopulateSessionMetrics(ProviderPulseViewModel vm, ProviderReading reading)
    {
        var usage = reading.Usage;
        if (usage is null)
        {
            return;
        }

        vm.HasSession = usage.SessionUsed is not null || usage.SessionWindow is not null;
        var usedPercent = usage.SessionPercent is { } precise
            ? Math.Clamp(precise, 0, 100)
            : CalculateUsedPercent(usage.SessionUsed, usage.SessionLimit);
        vm.SessionProgress = usedPercent / 100.0;
        vm.SessionUsageLabel = FormatUsageLabel(usedPercent, usage.SessionUsed);

        // Reset text
        if (usage.SessionWindow?.ResetsAt is { } sessionResets)
        {
            vm.SessionResetText = $"Resets {UsageFormatter.ResetCountdown(sessionResets)}";

            // Pace calculation
            var pace = UsagePace.Calculate(
                usedPercent,
                sessionResets,
                usage.SessionWindow.Duration);

            if (pace is not null)
            {
                vm.SessionPaceText = UsageFormatter.FormatPace(pace) ?? string.Empty;
                vm.SessionPaceProgress = pace.ExpectedUsedPercent / 100.0;
                vm.SessionPaceTone = PaceStyle.ToneFor(pace);
            }
        }

    }

    private static void PopulateWeekMetrics(ProviderPulseViewModel vm, ProviderReading reading)
    {
        var usage = reading.Usage;
        if (usage is null)
        {
            return;
        }

        vm.HasWeek = usage.WeekUsed is not null || usage.WeekWindow is not null;
        var usedPercent = usage.WeekPercent is { } precise
            ? Math.Clamp(precise, 0, 100)
            : CalculateUsedPercent(usage.WeekUsed, usage.WeekLimit);
        vm.WeekProgress = usedPercent / 100.0;
        vm.WeekUsageLabel = FormatUsageLabel(usedPercent, usage.WeekUsed);

        // Reset text
        if (usage.WeekWindow?.ResetsAt is { } weekResets)
        {
            vm.WeekResetText = $"Resets {UsageFormatter.ResetCountdown(weekResets)}";

            // Pace calculation
            var pace = UsagePace.Calculate(
                usedPercent,
                weekResets,
                usage.WeekWindow.Duration);

            if (pace is not null)
            {
                vm.WeekPaceText = UsageFormatter.FormatPace(pace) ?? string.Empty;
                vm.WeekPaceProgress = pace.ExpectedUsedPercent / 100.0;
                vm.WeekPaceTone = PaceStyle.ToneFor(pace);
            }
        }

    }

    private static void PopulateExtraUsage(ProviderPulseViewModel vm, ProviderReading reading)
    {
        var bucket = reading.Usage?.SpendingBucket;
        if (bucket is null)
        {
            vm.HasExtraUsage = false;
            vm.ExtraUsageLabel = "--";
            return;
        }

        vm.HasExtraUsage = true;

        switch (bucket.Kind)
        {
            case BucketKind.OverageSpend:
                // Extra usage: spent / monthly cap, plus the monthly rollover
                var resets = bucket.CycleEndsAt is { } cycleEnd ? $" · resets {UsageFormatter.ResetCountdown(cycleEnd)}" : string.Empty;
                vm.ExtraUsageLabel = $"Extra usage: {bucket.CurrencySymbol}{bucket.Consumed:F2} / {bucket.CurrencySymbol}{bucket.Ceiling:F2}{resets}";
                vm.ExtraUsageProgress = bucket.FillRatio;
                break;

            case BucketKind.PrepaidBalance:
                // Prepaid credits: remaining balance
                vm.ExtraUsageLabel = $"Balance: {bucket.CurrencySymbol}{bucket.Available:F2} remaining";
                vm.ExtraUsageProgress = 0; // No progress bar for prepaid
                break;
        }
    }

    private static void PopulateCostData(ProviderPulseViewModel vm, ProviderReading reading)
    {
        var consumption = reading.Usage?.Consumption;
        if (consumption is null || (consumption.TodayTokens.TotalConsumed == 0 && consumption.RollingWindowTokens.TotalConsumed == 0))
        {
            vm.HasCostData = false;
            return;
        }

        vm.HasCostData = true;

        // Today's consumption
        var todayTokens = consumption.TodayTokens.TotalConsumed;
        var todayCost = consumption.TodayCostUsd;
        vm.TodayCostText = UsageFormatter.FormatCurrency(todayCost);
        vm.TodayTokensText = UsageFormatter.FormatTokenCount(todayTokens);

        // Rolling window consumption
        var windowTokens = consumption.RollingWindowTokens.TotalConsumed;
        var windowCost = consumption.RollingWindowCostUsd;
        vm.MonthCostText = UsageFormatter.FormatCurrency(windowCost);
        vm.MonthTokensText = UsageFormatter.FormatTokenCount(windowTokens);
    }

    private static void PopulateExtras(ProviderPulseViewModel vm, ProviderReading reading)
    {
        var now = DateTimeOffset.UtcNow;
        var lanes = reading.Usage?.ExtraLanes?.Select(l => QuotaLaneViewModel.From(l, now)).ToList() ?? [];
        vm.ExtraLanes = lanes;
        vm.HasExtraLanes = lanes.Count > 0;

        var details = reading.Usage?.Details?.Select(DetailRowViewModel.From).ToList() ?? [];
        vm.Details = details;
        vm.HasDetails = details.Count > 0;

        // Surface the fetch error when data is shown anyway (stale or local-only), so the
        // user knows why quotas did not refresh.
        if (reading.Error is { Length: > 0 } error && reading.Usage is not null)
        {
            vm.ErrorText = error;
            vm.HasError = true;
        }

        if (reading.Health is { IsDegraded: true } health)
        {
            vm.ServiceStatusText = string.IsNullOrEmpty(health.Description) ? health.Indicator : health.Description;
            vm.ServiceStatusTone = health.Indicator is "major" or "critical" ? "Critical" : "Warning";
            vm.HasServiceIssue = true;
        }
    }

    private static double CalculateUsedPercent(long? used, long? limit)
    {
        if (used is null)
        {
            return 0;
        }

        // Claude readings report percentages with a limit of 100, so `used` is already the percentage.
        if (limit == 100)
        {
            return Math.Clamp(used.Value, 0, 100);
        }

        if (limit is null || limit <= 0)
        {
            return 0;
        }

        return Math.Clamp((double)used.Value / limit.Value * 100, 0, 100);
    }

    private static string FormatUsageLabel(double usedPercent, long? used)
    {
        if (used is null || used == 0)
        {
            return "0% used";
        }

        return $"{(int)Math.Round(usedPercent)}% used";
    }

    private static string FormatStatusSummary(ProviderReading reading)
    {
        if (reading.StatusSummary is not null)
        {
            return reading.StatusSummary;
        }

        return reading.Source switch
        {
            ReadingSource.LocalLog => $"Updated {UsageFormatter.FormatRelativeTime(reading.CapturedAt)}",
            ReadingSource.Api => "API",
            ReadingSource.Cli => "CLI",
            _ => "No data"
        };
    }
}
