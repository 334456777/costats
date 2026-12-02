using costats.Core.Pulse;

namespace costats.App.ViewModels;

/// <summary>An extra quota meter (model-scoped weekly, Daily Routines, monthly spend cap).</summary>
public sealed record QuotaLaneViewModel(
    string Title,
    double Progress,
    string UsageLabel,
    string ResetText,
    string PaceText,
    double PaceProgress,
    string PaceTone)
{
    public bool HasPace => PaceText.Length > 0;

    public static QuotaLaneViewModel From(QuotaLane lane, DateTimeOffset now)
    {
        var used = Math.Clamp(lane.UsedPercent, 0, 100);
        var resetText = lane.ResetsAt is { } resets
            ? $"Resets {UsageFormatter.ResetCountdown(resets, now)}"
            : lane.ResetDescription ?? string.Empty;

        var pace = lane.ResetsAt is { } at && lane.Window is { } window
            ? UsagePace.Calculate(used, at, window, now)
            : null;

        var label = lane.Id == "claude-extra-usage" && lane.ResetDescription is { } spend
            ? $"{Math.Round(used):0}% · {spend}"
            : $"{Math.Round(used):0}% used";

        return new QuotaLaneViewModel(
            lane.Title,
            used / 100.0,
            label,
            resetText,
            UsageFormatter.FormatPace(pace, now) ?? string.Empty,
            pace is null ? double.NaN : pace.ExpectedUsedPercent / 100.0,
            PaceStyle.ToneFor(pace));
    }
}

/// <summary>A label/value detail row beneath the meters.</summary>
/// <param name="Tone">A <see cref="DetailTone"/> name; the view maps it to a theme brush.</param>
public sealed record DetailRowViewModel(string Label, string Value, string Secondary, double Progress, bool HasProgress, string Tone)
{
    public bool HasSecondary => Secondary.Length > 0;

    public static DetailRowViewModel From(DetailRow row) => new(
        row.Label,
        row.Value,
        row.Secondary ?? string.Empty,
        row.Progress ?? 0,
        row.Progress.HasValue,
        row.Tone.ToString());
}

/// <summary>Pace tick tones: green with quota in reserve, red when running ahead of pace.</summary>
public static class PaceStyle
{
    public const string Neutral = "Neutral";
    public const string Reserve = "Reserve";
    public const string Deficit = "Deficit";

    public static string ToneFor(UsagePace? pace) => pace?.Stage switch
    {
        null or PaceStage.OnTrack => Neutral,
        PaceStage.SlightlyBehind or PaceStage.Behind or PaceStage.FarBehind => Reserve,
        _ => Deficit
    };
}
