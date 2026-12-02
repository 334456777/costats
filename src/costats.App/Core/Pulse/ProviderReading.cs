namespace costats.Core.Pulse;

public sealed record ProviderReading(
    UsagePulse? Usage,
    IdentityCard? Identity,
    string? StatusSummary,
    DateTimeOffset CapturedAt,
    ReadingConfidence Confidence,
    ReadingSource Source)
{
    /// <summary>Vendor status-page health, when known.</summary>
    public ServiceHealth? Health { get; init; }

    /// <summary>Last fetch error to surface even when stale data is still displayed.</summary>
    public string? Error { get; init; }
}
