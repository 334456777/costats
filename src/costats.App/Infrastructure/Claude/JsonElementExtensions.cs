using System.Text.Json;
using costats.Core.Pulse;

namespace costats.Infrastructure.Claude;

/// <summary>
/// Lenient property readers for Claude's JSON. A missing property, a value of another kind, or an element
/// that is not an object yields null (or 0), never an exception, so one odd field cannot break a parse.
/// </summary>
internal static class JsonElementExtensions
{
    /// <summary>The string value of <paramref name="key"/>, or null when it is missing or not a string.</summary>
    public static string? GetStringOrNull(this JsonElement element, string key)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(key, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>The first of <paramref name="keys"/> that holds a non-blank string, trimmed; null when none does.</summary>
    public static string? GetTrimmedString(this JsonElement element, params ReadOnlySpan<string> keys)
    {
        foreach (var key in keys)
        {
            if (element.GetStringOrNull(key)?.Trim() is { Length: > 0 } text)
            {
                return text;
            }
        }

        return null;
    }

    /// <summary>
    /// A token count as a non-negative <see cref="long"/>. Fractional numbers are truncated and numbers beyond
    /// <see cref="long.MaxValue"/> clamp to it, instead of throwing.
    /// </summary>
    public static long GetTokenCount(this JsonElement element, string key)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(key, out var value)
            || value.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        if (value.TryGetInt64(out var whole))
        {
            return SaturatingMath.NonNegative(whole);
        }

        var number = value.GetDouble();
        if (!double.IsFinite(number))
        {
            return number > 0 ? long.MaxValue : 0;
        }

        return number <= 0 ? 0 : number >= long.MaxValue ? long.MaxValue : (long)number;
    }
}
