namespace costats.Core.Pulse;

/// <summary>
/// Defines per-token pricing for a specific model.
/// All rates are in USD per single token.
/// </summary>
public sealed record ModelRateCard
{
    public required decimal InputRate { get; init; }
    public required decimal OutputRate { get; init; }
    public required decimal CacheReadRate { get; init; }
    public decimal CacheWriteRate { get; init; }

    // Tiered pricing (optional) - rates above threshold
    public long? TierThreshold { get; init; }
    public decimal? InputRateAboveTier { get; init; }
    public decimal? OutputRateAboveTier { get; init; }
    public decimal? CacheReadRateAboveTier { get; init; }
    public decimal? CacheWriteRateAboveTier { get; init; }

    /// <summary>
    /// Computes total cost for a token ledger using this rate card.
    /// </summary>
    public decimal ComputeCost(TokenLedger ledger)
    {
        var inputCost = ComputeTieredCost(ledger.StandardInput, InputRate, InputRateAboveTier);
        var outputCost = ComputeTieredCost(ledger.GeneratedOutput, OutputRate, OutputRateAboveTier);
        var cacheReadCost = ComputeTieredCost(ledger.CachedInput, CacheReadRate, CacheReadRateAboveTier);
        var cacheWriteCost = ComputeTieredCost(ledger.CacheWriteInput, CacheWriteRate, CacheWriteRateAboveTier);

        return inputCost + outputCost + cacheReadCost + cacheWriteCost;
    }

    private decimal ComputeTieredCost(long tokens, decimal baseRate, decimal? aboveRate)
    {
        if (tokens <= 0) return 0;

        if (TierThreshold is not { } threshold || aboveRate is not { } above)
        {
            return tokens * baseRate;
        }

        var belowCount = Math.Min(tokens, threshold);
        var aboveCount = Math.Max(0, tokens - threshold);

        return (belowCount * baseRate) + (aboveCount * above);
    }
}

/// <summary>
/// Central registry of Codex/OpenAI model pricing information.
/// Claude pricing lives in <c>costats.Infrastructure.Claude.ClaudePricing</c>, which
/// prices each request individually (long-context tiers apply per request).
/// </summary>
public static class TariffRegistry
{
    private static readonly Dictionary<string, ModelRateCard> CodexRates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-5"] = new ModelRateCard
        {
            InputRate = 0.00000125m,
            OutputRate = 0.00001m,
            CacheReadRate = 0.000000125m
        },
        ["gpt-5.2"] = new ModelRateCard
        {
            InputRate = 0.00000175m,
            OutputRate = 0.000014m,
            CacheReadRate = 0.000000175m
        },
        ["o3"] = new ModelRateCard
        {
            InputRate = 0.00001m,
            OutputRate = 0.00004m,
            CacheReadRate = 0.0000025m
        },
        ["o4-mini"] = new ModelRateCard
        {
            InputRate = 0.0000011m,
            OutputRate = 0.0000044m,
            CacheReadRate = 0.000000275m
        }
    };

    private static readonly ModelRateCard CodexFallbackRate = new()
    {
        InputRate = 0.0000015m,
        OutputRate = 0.000012m,
        CacheReadRate = 0.00000015m
    };

    /// <summary>
    /// Finds the rate card for a Codex/OpenAI model. Returns fallback if not found.
    /// </summary>
    public static ModelRateCard FindCodexRate(string rawModelName)
    {
        var normalized = NormalizeCodexModel(rawModelName);
        return CodexRates.GetValueOrDefault(normalized) ?? CodexFallbackRate;
    }

    /// <summary>
    /// Strips vendor prefixes and "-codex" suffix from Codex model names.
    /// </summary>
    private static string NormalizeCodexModel(string raw)
    {
        var trimmed = raw.Trim();

        if (trimmed.StartsWith("openai/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[7..];

        var codexIdx = trimmed.IndexOf("-codex", StringComparison.OrdinalIgnoreCase);
        if (codexIdx > 0)
        {
            var candidate = trimmed[..codexIdx];
            if (CodexRates.ContainsKey(candidate))
                return candidate;
        }

        return trimmed;
    }
}
