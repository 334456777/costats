namespace costats.Core.Pulse;

/// <summary>
/// Overflow-safe arithmetic for token counters.
/// Token totals across many sessions (especially cache reads) routinely exceed
/// <see cref="int.MaxValue"/>; even <see cref="long"/> sums must never wrap negative.
/// </summary>
public static class SaturatingMath
{
    /// <summary>Adds two non-negative counters, clamping at <see cref="long.MaxValue"/>.</summary>
    public static long Add(long a, long b)
    {
        a = Math.Max(0, a);
        b = Math.Max(0, b);
        return a > long.MaxValue - b ? long.MaxValue : a + b;
    }

    public static long Add(long a, long b, long c) => Add(Add(a, b), c);

    public static long Add(long a, long b, long c, long d) => Add(Add(a, b), Add(c, d));

    /// <summary>Clamps a JSON-supplied counter into the non-negative range.</summary>
    public static long NonNegative(long value) => value < 0 ? 0 : value;
}
