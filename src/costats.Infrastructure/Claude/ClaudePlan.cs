namespace costats.Infrastructure.Claude;

/// <summary>
/// Infers the Claude subscription plan label from OAuth credentials, web account
/// memberships, or CLI auth status. Never invents a plan: unknown input yields null.
/// </summary>
public static class ClaudePlan
{
    private enum Kind { Max, Pro, Team, Enterprise, Ultra }

    /// <summary>OAuth credentials: <c>subscriptionType</c> wins, <c>rateLimitTier</c> is the fallback.</summary>
    public static string? FromOAuth(string? subscriptionType, string? rateLimitTier)
    {
        var plan = FromWords(subscriptionType) ?? FromTier(rateLimitTier);
        return plan is null ? null : Label(plan.Value, rateLimitTier);
    }

    /// <summary>Web account membership: rate-limit tier, then billing type, then seat tier for teams.</summary>
    public static string? FromWebAccount(string? rateLimitTier, string? billingType, string? seatTier)
    {
        var plan = FromTier(rateLimitTier);
        if (plan is null)
        {
            var tier = Normalize(rateLimitTier);
            if (Normalize(billingType).Contains("stripe") && tier.Contains("claude"))
            {
                plan = Kind.Pro;
            }
        }

        if (plan is not null && plan != Kind.Team)
        {
            return Label(plan.Value, rateLimitTier);
        }

        return Normalize(seatTier) switch
        {
            "team_standard" => "Team Standard",
            "team_tier_1" => "Team Premium",
            _ => plan is null ? null : Label(plan.Value, rateLimitTier)
        };
    }

    /// <summary>CLI <c>claude auth status --json</c>: subscriptionType plus planTier (e.g. "max_5x").</summary>
    public static string? FromCliStatus(string? subscriptionType, string? planTier)
        => FromOAuth(subscriptionType, planTier);

    private static string Label(Kind plan, string? rateLimitTier)
    {
        var name = plan switch
        {
            Kind.Max => "Max",
            Kind.Pro => "Pro",
            Kind.Team => "Team",
            Kind.Enterprise => "Enterprise",
            _ => "Ultra"
        };

        return plan == Kind.Max && MaxMultiplier(rateLimitTier) is { } multiplier
            ? $"{name} {multiplier}"
            : name;
    }

    private static Kind? FromTier(string? rateLimitTier)
    {
        var tier = Normalize(rateLimitTier);
        if (tier.Contains("max")) return Kind.Max;
        if (tier.Contains("pro")) return Kind.Pro;
        if (tier.Contains("team")) return Kind.Team;
        if (tier.Contains("enterprise")) return Kind.Enterprise;
        return null;
    }

    private static Kind? FromWords(string? text)
    {
        var words = Words(text);
        if (words.Count == 0) return null;
        if (words.Contains("max")) return Kind.Max;
        if (words.Contains("pro")) return Kind.Pro;
        if (words.Contains("team")) return Kind.Team;
        if (words.Contains("enterprise")) return Kind.Enterprise;
        if (words.Contains("ultra")) return Kind.Ultra;
        return null;
    }

    /// <summary>"default_claude_max_20x" → "20x".</summary>
    private static string? MaxMultiplier(string? rateLimitTier)
    {
        var words = Words(rateLimitTier);
        var index = words.IndexOf("max");
        if (index < 0 || index + 1 >= words.Count) return null;

        var candidate = words[index + 1];
        return candidate.Length > 1 && candidate[^1] == 'x' && int.TryParse(candidate[..^1], out _)
            ? candidate
            : null;
    }

    private static string Normalize(string? text) => text?.Trim().ToLowerInvariant() ?? string.Empty;

    private static List<string> Words(string? text)
    {
        var normalized = Normalize(text);
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= normalized.Length; i++)
        {
            var isWordChar = i < normalized.Length && char.IsLetterOrDigit(normalized[i]);
            if (isWordChar && start < 0) start = i;
            else if (!isWordChar && start >= 0)
            {
                words.Add(normalized[start..i]);
                start = -1;
            }
        }

        return words;
    }
}
