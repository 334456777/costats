namespace costats.Core.Pulse;

/// <summary>
/// Usage for the widget: the 5-hour session and weekly meters, further meters (model-scoped
/// weekly limits, Daily Routines, a monthly spend cap), spend, token/cost history and detail rows.
/// </summary>
public sealed record UsagePulse(
    QuotaLane? Session,
    QuotaLane? Week,
    IReadOnlyList<QuotaLane> ExtraLanes,
    MonetaryBucket? SpendingBucket,
    ConsumptionDigest? Consumption,
    IReadOnlyList<DetailRow> Details);
