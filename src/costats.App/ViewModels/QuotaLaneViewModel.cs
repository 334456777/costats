using costats.Core.Pulse;

namespace costats.App.ViewModels;

/// <summary>An extra quota meter (model-scoped weekly, Daily Routines, monthly spend cap).</summary>
public sealed record QuotaLaneViewModel(string Title, double Progress, string UsageLabel, string ResetText, string PaceText)
{
    public bool HasPace => PaceText.Length > 0;

    public static QuotaLaneViewModel From(QuotaLane lane, DateTimeOffset now)
    {
        var used = Math.Clamp(lane.UsedPercent, 0, 100);
        var resetText = lane.ResetsAt is { } resets
            ? $"Resets {UsageFormatter.ResetCountdown(resets, now)}"
            : lane.ResetDescription ?? string.Empty;

        var pace = lane.ResetsAt is { } at && lane.Window is { } window
            ? UsageFormatter.FormatPace(UsagePace.Calculate(used, at, window)) ?? string.Empty
            : string.Empty;

        var label = lane.Id == "claude-extra-usage" && lane.ResetDescription is { } spend
            ? $"{Math.Round(used):0}% · {spend}"
            : $"{Math.Round(used):0}% used";

        return new QuotaLaneViewModel(lane.Title, used / 100.0, label, resetText, pace);
    }
}

/// <summary>A label/value detail row beneath the meters.</summary>
public sealed record DetailRowViewModel(string Label, string Value, string Secondary, double Progress, bool HasProgress, string ValueColor)
{
    public bool HasSecondary => Secondary.Length > 0;

    public static DetailRowViewModel From(DetailRow row) => new(
        row.Label,
        row.Value,
        row.Secondary ?? string.Empty,
        row.Progress ?? 0,
        row.Progress.HasValue,
        row.Tone switch
        {
            DetailTone.Critical => "#DC2626",
            DetailTone.Warning => "#C2410C",
            DetailTone.Muted => "#5C5975",
            _ => "#1E1B2E"
        });
}
