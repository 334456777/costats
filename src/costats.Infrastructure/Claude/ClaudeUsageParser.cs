using System.Globalization;
using System.Text;
using System.Text.Json;

namespace costats.Infrastructure.Claude;

/// <summary>
/// Parses the usage payload shared by <c>api.anthropic.com/api/oauth/usage</c> and
/// <c>claude.ai/api/organizations/{org}/usage</c>. Each optional block is parsed
/// independently: a malformed block is dropped without hiding the others.
/// </summary>
public static class ClaudeUsageParser
{
    public const int MaxResetCount = 50;
    public const int MaxResetGrantRecords = 200;

    private static readonly string[] RoutineKeys =
    [
        "seven_day_routines",
        "seven_day_claude_routines",
        "claude_routines",
        "routines",
        "routine",
        "seven_day_cowork",
        "cowork"
    ];

    public sealed record ParsedUsage(
        ClaudeRateWindow? Session,
        ClaudeRateWindow? Weekly,
        ClaudeNamedWindow? ModelWeekly,
        IReadOnlyList<ClaudeNamedWindow> ExtraWindows,
        ExtraUsageRaw? ExtraUsage,
        ClaudeResetCredits? ResetCredits,
        ClaudeCloudCredits? CloudCredits)
    {
        public bool HasQuotaWindow => Session is not null || Weekly is not null || ModelWeekly is not null || ExtraWindows.Count > 0;
    }

    /// <summary>Raw extra-usage block; amounts are still in minor units (cents).</summary>
    public sealed record ExtraUsageRaw(bool? IsEnabled, double UsedCents, double LimitCents, string Currency);

    public static ParsedUsage Parse(string json, DateTimeOffset now)
    {
        using var document = JsonDocument.Parse(json);
        return Parse(document.RootElement, now);
    }

    public static ParsedUsage Parse(JsonElement root, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.InvalidResponse, "Claude usage response was not a JSON object.");
        }

        var session = Window(root, "five_hour");
        var weekly = Window(root, "seven_day") ?? Window(root, "seven_day_oauth_apps");

        ClaudeNamedWindow? modelWeekly = null;
        if (Window(root, "seven_day_sonnet") is { } sonnet)
        {
            modelWeekly = new ClaudeNamedWindow("claude-weekly-sonnet", "Sonnet only", sonnet);
        }
        else if (Window(root, "seven_day_opus") is { } opus)
        {
            modelWeekly = new ClaudeNamedWindow("claude-weekly-opus", "Opus only", opus);
        }

        var extraWindows = new List<ClaudeNamedWindow>();
        extraWindows.AddRange(ScopedWeeklyLimits(root));
        foreach (var key in RoutineKeys)
        {
            if (root.TryGetProperty(key, out var block) && block.ValueKind == JsonValueKind.Object)
            {
                if (Window(block) is { } routines)
                {
                    extraWindows.Add(new ClaudeNamedWindow("claude-routines", "Daily Routines", routines));
                }

                break;
            }
        }

        return new ParsedUsage(
            session,
            weekly,
            modelWeekly,
            extraWindows,
            root.TryGetProperty("extra_usage", out var extra) ? ParseExtraUsage(extra) : null,
            root.TryGetProperty("cedar_ember", out var resets) ? ParseResetCredits(resets, now) : null,
            root.TryGetProperty("iguana_necktie", out var cloud) ? ParseCloudCredits(cloud) : null);
    }

    /// <summary>
    /// Extra usage block. Accepts <c>monthly_limit</c> (OAuth) or <c>monthly_credit_limit</c> (Web).
    /// </summary>
    public static ExtraUsageRaw? ParseExtraUsage(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object) return null;

        bool? enabled = block.TryGetProperty("is_enabled", out var e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? e.GetBoolean()
            : null;

        var used = NumberOrNumericString(block, "used_credits");
        var limit = NumberOrNumericString(block, "monthly_limit") ?? NumberOrNumericString(block, "monthly_credit_limit");
        if (used is null || limit is null || used < 0 || limit < 0) return null;

        var currency = block.TryGetProperty("currency", out var c) && c.ValueKind == JsonValueKind.String
            ? c.GetString()?.Trim()
            : null;

        return new ExtraUsageRaw(enabled, used.Value, limit.Value, string.IsNullOrEmpty(currency) ? "USD" : currency.ToUpperInvariant());
    }

    /// <summary>
    /// Limit Reset Credits: sums <c>resets_left</c> over eligible, unpaused, started and unexpired grants.
    /// Unreadable grants are dropped; implausible inventories (&gt;50 resets, &gt;200 grants) show nothing.
    /// </summary>
    public static ClaudeResetCredits? ParseResetCredits(JsonElement block, DateTimeOffset now)
    {
        if (block.ValueKind != JsonValueKind.Object) return null;
        if (!block.TryGetProperty("eligible", out var eligible) || eligible.ValueKind != JsonValueKind.True) return null;
        if (!block.TryGetProperty("grants", out var grants) || grants.ValueKind != JsonValueKind.Array) return null;
        if (grants.GetArrayLength() > MaxResetGrantRecords) return null;

        var expirations = new List<DateTimeOffset?>();
        foreach (var grant in grants.EnumerateArray())
        {
            if (!TryReadGrant(grant, out var left, out var startsAt, out var endsAt, out var paused)) continue;
            if (paused || left <= 0) continue;
            if (startsAt is { } start && start > now) continue;
            if (endsAt is { } end && end <= now) continue;
            if (left > MaxResetCount - expirations.Count) return null;

            for (var i = 0; i < left; i++) expirations.Add(endsAt);
        }

        if (expirations.Count == 0) return null;

        expirations.Sort((a, b) => (a, b) switch
        {
            ({ } x, { } y) => x.CompareTo(y),
            (not null, null) => -1,
            (null, not null) => 1,
            _ => 0
        });

        return new ClaudeResetCredits(expirations);
    }

    /// <summary>
    /// Cloud-session credits. <c>*_dollars</c> fields are already USD (never divided by 100);
    /// <c>resets_at</c> is an expiration. The reported remaining amount wins when present.
    /// </summary>
    public static ClaudeCloudCredits? ParseCloudCredits(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object) return null;

        var limit = Number(block, "limit_dollars");
        if (limit is not { } l || l <= 0) return null;

        var used = OptionalNumber(block, "used_dollars", out var usedInvalid);
        var remaining = OptionalNumber(block, "remaining_dollars", out var remainingInvalid);
        if (usedInvalid || remainingInvalid) return null;
        if (used is { } u && (u < 0 || u > l)) return null;
        if (remaining is { } r && (r < 0 || r > l)) return null;

        var resolvedRemaining = remaining ?? (used is { } usedValue ? l - usedValue : null);
        if (resolvedRemaining is null) return null;

        DateTimeOffset? expiresAt = null;
        if (block.TryGetProperty("resets_at", out var reset) && reset.ValueKind != JsonValueKind.Null)
        {
            if (reset.ValueKind != JsonValueKind.String || !TryParseIso(reset.GetString(), out var parsed)) return null;
            expiresAt = parsed;
        }

        var locked = block.TryGetProperty("locked_reason", out var reason)
            && reason.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(reason.GetString());

        var limitDollars = (decimal)l;
        var remainingDollars = (decimal)resolvedRemaining.Value;
        return new ClaudeCloudCredits(limitDollars, limitDollars - remainingDollars, remainingDollars, expiresAt, locked);
    }

    /// <summary>
    /// Model-scoped weekly limits from <c>limits[]</c> (<c>kind: weekly_scoped</c>, <c>group: weekly</c>).
    /// Generic "All models" scopes stay in the main weekly row; malformed entries are skipped individually.
    /// </summary>
    public static IReadOnlyList<ClaudeNamedWindow> ScopedWeeklyLimits(JsonElement root)
    {
        if (!root.TryGetProperty("limits", out var limits) || limits.ValueKind != JsonValueKind.Array) return [];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ClaudeNamedWindow>();
        foreach (var entry in limits.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (String(entry, "group") != "weekly" || String(entry, "kind") != "weekly_scoped") continue;
            if (Number(entry, "percent") is not { } percent) continue;

            JsonElement model = default;
            var hasModel = entry.TryGetProperty("scope", out var scope)
                && scope.ValueKind == JsonValueKind.Object
                && scope.TryGetProperty("model", out model)
                && model.ValueKind == JsonValueKind.Object;
            if (!hasModel) continue;

            var name = String(model, "display_name")?.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            var modelId = String(model, "id")?.Trim();
            if (IsAllModels(modelId, name)) continue;

            var slug = Slug(string.IsNullOrEmpty(modelId) ? name : modelId);
            if (slug.Length == 0) continue;

            var id = $"claude-weekly-scoped-{slug}";
            if (!seen.Add(id)) continue;

            DateTimeOffset? resetsAt = TryParseIso(String(entry, "resets_at"), out var reset) ? reset : null;
            result.Add(new ClaudeNamedWindow(id, $"{name} only", new ClaudeRateWindow(percent, resetsAt)));
        }

        return result;
    }

    /// <summary>Lowercase alphanumerics separated by single dashes ("Claude Fable 5" → "claude-fable-5").</summary>
    public static string Slug(string value)
    {
        var builder = new StringBuilder(value.Length);
        var lastWasDash = false;
        foreach (var ch in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(ch);
                lastWasDash = false;
            }
            else if (!lastWasDash)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }

        return builder.ToString().Trim('-');
    }

    public static bool TryParseIso(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!DateTimeOffset.TryParse(
                text.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out value))
        {
            return false;
        }

        return true;
    }

    private static bool IsAllModels(string? modelId, string modelName)
    {
        if (Slug(modelName) == "all-models") return true;
        if (string.IsNullOrEmpty(modelId)) return false;
        var idSlug = Slug(modelId);
        return idSlug == "all-models" || idSlug.EndsWith("-all-models", StringComparison.Ordinal);
    }

    private static bool TryReadGrant(JsonElement grant, out int left, out DateTimeOffset? startsAt, out DateTimeOffset? endsAt, out bool paused)
    {
        left = 0;
        startsAt = null;
        endsAt = null;
        paused = false;

        if (grant.ValueKind != JsonValueKind.Object) return false;
        if (!grant.TryGetProperty("resets_left", out var leftElement) || !leftElement.TryGetInt32(out left) || left < 0) return false;
        if (!grant.TryGetProperty("paused", out var pausedElement) || pausedElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        paused = pausedElement.GetBoolean();

        if (grant.TryGetProperty("resets_total", out var total) && total.ValueKind != JsonValueKind.Null)
        {
            if (!total.TryGetInt32(out var totalValue) || totalValue < left) return false;
        }

        if (!TryReadBound(grant, "starts_at", out startsAt)) return false;
        if (!TryReadBound(grant, "ends_at", out endsAt)) return false;
        return true;
    }

    private static bool TryReadBound(JsonElement grant, string key, out DateTimeOffset? value)
    {
        value = null;
        if (!grant.TryGetProperty(key, out var element) || element.ValueKind == JsonValueKind.Null) return true;
        if (element.ValueKind != JsonValueKind.String || !TryParseIso(element.GetString(), out var parsed)) return false;
        value = parsed;
        return true;
    }

    private static ClaudeRateWindow? Window(JsonElement root, string key)
        => root.TryGetProperty(key, out var block) ? Window(block) : null;

    private static ClaudeRateWindow? Window(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object) return null;
        if (Number(block, "utilization") is not { } utilization) return null;
        DateTimeOffset? resetsAt = TryParseIso(String(block, "resets_at"), out var reset) ? reset : null;
        return new ClaudeRateWindow(Math.Clamp(utilization, 0, 100), resetsAt);
    }

    /// <summary>Finite JSON number only: booleans and strings never count as percentages.</summary>
    private static double? Number(JsonElement element, string key)
    {
        if (!element.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number) return null;
        var number = value.GetDouble();
        return double.IsFinite(number) ? number : null;
    }

    private static double? OptionalNumber(JsonElement element, string key, out bool invalid)
    {
        invalid = false;
        if (!element.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Number || !double.IsFinite(value.GetDouble()))
        {
            invalid = true;
            return null;
        }

        return value.GetDouble();
    }

    private static double? NumberOrNumericString(JsonElement element, string key)
    {
        if (!element.TryGetProperty(key, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number when double.IsFinite(value.GetDouble()) => value.GetDouble(),
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                && double.IsFinite(parsed) => parsed,
            _ => null
        };
    }

    private static string? String(JsonElement element, string key)
        => element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
