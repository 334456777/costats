namespace costats.Core.Pulse;

/// <summary>
/// An additional quota meter beyond the session and weekly windows, such as a
/// model-scoped weekly limit ("Fable only"), Daily Routines, or a monthly spend cap.
/// </summary>
public sealed record QuotaLane(
    string Id,
    string Title,
    double UsedPercent,
    DateTimeOffset? ResetsAt,
    TimeSpan? Window,
    string? ResetDescription = null);

/// <summary>
/// A label/value row shown beneath the quota meters (reset credits, cloud credits,
/// subscription renewal, Admin API spend, service status, ...).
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

/// <summary>
/// Provider-wide service health from the vendor status page.
/// </summary>
public sealed record ServiceHealth(string Indicator, string Description, DateTimeOffset CheckedAt)
{
    public bool IsDegraded => Indicator is not ("none" or "");
}
