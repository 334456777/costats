namespace costats.Core.Pulse;

/// <summary>The latest Claude reading (null before the first read) and whether a visible refresh is running.</summary>
public sealed record PulseState(ProviderReading? Reading, DateTimeOffset LastRefresh, bool IsRefreshing)
{
    public static PulseState Empty { get; } = new(null, DateTimeOffset.MinValue, IsRefreshing: false);
}
