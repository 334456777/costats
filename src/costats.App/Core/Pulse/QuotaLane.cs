namespace costats.Core.Pulse;

/// <summary>
/// A quota meter: the 5-hour session, the weekly limit, a model-scoped weekly limit,
/// Daily Routines, or a monthly spend cap.
/// </summary>
/// <param name="Window">Length of the window, for the pace tick; null when it is not known.</param>
/// <param name="ResetDescription">Reset text to show when <paramref name="ResetsAt"/> is unknown.</param>
/// <param name="Spend">Money spent against a spend cap ("$25.00 / $100.00"), shown beside the percentage.</param>
public sealed record QuotaLane(
    string Id,
    string Title,
    double UsedPercent,
    DateTimeOffset? ResetsAt,
    TimeSpan? Window,
    string? ResetDescription = null,
    string? Spend = null);

/// <summary>
/// A label/value row shown beneath the quota meters (reset credits, cloud credits,
/// subscription renewal, Admin API spend, top projects).
/// </summary>
public sealed record DetailRow(
    string Id,
    string Label,
    string Value,
    string? Secondary = null,
    double? Progress = null,
    DetailTone Tone = DetailTone.Normal);

public enum DetailTone
{
    Normal,
    Muted,
    Warning,
    Critical
}

/// <summary>Claude's overall state from status.claude.com (Statuspage indicator: none, minor, major, critical, maintenance).</summary>
public sealed record ServiceHealth(string Indicator, DateTimeOffset CheckedAt)
{
    public bool IsHealthy => Indicator is "none";

    public bool IsCritical => Indicator is "major" or "critical";

    public string Label => Indicator switch
    {
        "none" => "服务正常",
        "minor" => "部分服务降级",
        "major" => "部分服务中断",
        "critical" => "服务严重中断",
        "maintenance" => "正在维护",
        "" => "状态未知",
        _ => "服务异常"
    };
}
