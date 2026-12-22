namespace costats.Core.Pulse;

/// <summary>One Claude refresh: the usage shown in the widget plus the header line.</summary>
/// <param name="Usage">Null when no source returned anything (the header then shows the error).</param>
/// <param name="Plan">Plan chip text, e.g. "Max 20x"; null when unknown.</param>
public sealed record ProviderReading(UsagePulse? Usage, string? Plan, string StatusSummary)
{
    /// <summary>Vendor status-page health, when known.</summary>
    public ServiceHealth? Health { get; init; }

    /// <summary>Whether the status check is on: the widget then shows its card, with or without <see cref="Health"/>.</summary>
    public bool ShowsServiceStatus { get; init; }

    /// <summary>Last fetch error to surface even when stale data is still displayed.</summary>
    public string? Error { get; init; }

    /// <summary>The signed-in account's email, shown when the pointer rests on the header line.</summary>
    public string? Account { get; init; }

    /// <summary>When model prices were last read from Anthropic's pricing page; null while the bundled ones are used.</summary>
    public DateTimeOffset? PricesUpdatedAt { get; init; }

    /// <summary>How the widget shows this reading's money (the display currency and its exchange rate).</summary>
    public MoneyFormat Money { get; init; } = MoneyFormat.Usd;
}
