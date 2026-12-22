using System.Text.RegularExpressions;
using costats.Core.Pulse;

namespace costats.Infrastructure.Claude;

/// <summary>
/// Per-request Claude API pricing (USD per token), matching Anthropic's published rates.
/// Long-context tiers apply per request: when one request's prompt (uncached input +
/// cache reads + cache writes) exceeds the threshold, all of its tokens use the higher rates.
/// The <c>published</c> arguments are the prices <see cref="ClaudePriceListClient"/> read from Anthropic's pricing
/// page. They win over the bundled table, which covers offline use and models the page no longer lists.
/// </summary>
public static partial class ClaudePricing
{
    public sealed record Rates(
        decimal Input,
        decimal Output,
        decimal CacheWrite,
        decimal CacheRead,
        long? Threshold = null,
        decimal? InputAbove = null,
        decimal? OutputAbove = null,
        decimal? CacheWriteAbove = null,
        decimal? CacheReadAbove = null,
        decimal? CacheWrite1h = null,
        decimal? CacheWrite1hAbove = null);

    private static readonly Rates Sonnet45 = new(3e-6m, 1.5e-5m, 3.75e-6m, 3e-7m, 200_000, 6e-6m, 2.25e-5m, 7.5e-6m, 6e-7m);
    private static readonly Rates SonnetFlat = new(3e-6m, 1.5e-5m, 3.75e-6m, 3e-7m);
    private static readonly Rates Opus45 = new(5e-6m, 2.5e-5m, 6.25e-6m, 5e-7m);
    private static readonly Rates Opus4 = new(1.5e-5m, 7.5e-5m, 1.875e-5m, 1.5e-6m);
    private static readonly Rates Haiku45 = new(1e-6m, 5e-6m, 1.25e-6m, 1e-7m);
    private static readonly Rates Haiku35 = new(8e-7m, 4e-6m, 1e-6m, 8e-8m);

    // Source: https://platform.claude.com/docs/en/about-claude/pricing (checked 2026-12-22).
    // Cache reads are 0.1x input except Opus/Sonnet 5.5–5.6 (0.05x) and Fable/Mythos 5.1–5.2 (0.025x).
    private static readonly Rates Opus55 = new(4e-6m, 2e-5m, 5e-6m, 2e-7m);
    private static readonly Rates Sonnet55 = new(2e-6m, 1e-5m, 2.5e-6m, 1e-7m);
    private static readonly Rates Fable52 = new(8e-6m, 4e-5m, 1e-5m, 2e-7m);
    private static readonly Rates Fable51 = new(1e-5m, 5e-5m, 1.25e-5m, 2.5e-7m);
    private static readonly Rates Fable5 = new(1e-5m, 5e-5m, 1.25e-5m, 1e-6m);

    private static readonly Dictionary<string, Rates> Table = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-fable-5-2"] = Fable52,
        ["claude-fable-5-1"] = Fable51,
        ["claude-fable-5"] = Fable5,
        ["claude-mythos-5-2"] = Fable52,
        ["claude-mythos-5-1"] = Fable51,
        ["claude-mythos-5"] = Fable5,
        ["claude-opus-5-6"] = Opus55,
        ["claude-opus-5-5"] = Opus55,
        ["claude-opus-5"] = Opus45,
        ["claude-sonnet-5-6"] = Sonnet55,
        ["claude-sonnet-5-5"] = Sonnet55,
        ["claude-sonnet-5"] = new(2e-6m, 1e-5m, 2.5e-6m, 2e-7m),
        // Haiku 5.5: prompts over 100K tokens (input + cache reads + writes) use the higher rates.
        ["claude-haiku-5-5"] = new(1e-7m, 5e-7m, 1.25e-7m, 1e-8m, 100_000, 5e-7m, 2.5e-6m, 6.25e-7m, 5e-8m),
        ["claude-opus-4-8"] = Opus45,
        ["claude-opus-4-7"] = Opus45,
        ["claude-opus-4-6"] = Opus45,
        ["claude-opus-4-5"] = Opus45,
        ["claude-opus-4-1"] = Opus4,
        ["claude-opus-4"] = Opus4,
        ["claude-sonnet-4-6"] = SonnetFlat,
        ["claude-sonnet-4-5"] = Sonnet45,
        ["claude-sonnet-4"] = Sonnet45,
        ["claude-3-7-sonnet"] = SonnetFlat,
        ["claude-3-5-sonnet"] = SonnetFlat,
        ["claude-haiku-4-5"] = Haiku45,
        ["claude-3-5-haiku"] = Haiku35
    };

    // Opus 4.6 / Sonnet 4.6 used long-context pricing until full-context standard pricing (2026-03-13).
    private static readonly DateTimeOffset FullContextStandardPricingCutoff = DateTimeOffset.FromUnixTimeSeconds(1_773_360_000);

    private static readonly Dictionary<string, Rates> HistoricalLongContext = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-opus-4-6"] = new(5e-6m, 2.5e-5m, 6.25e-6m, 5e-7m, 200_000, 1e-5m, 3.75e-5m, 1.25e-5m, 1e-6m),
        ["claude-sonnet-4-6"] = Sonnet45
    };

    /// <summary>
    /// Strips provider prefixes (<c>anthropic.</c>, Bedrock region routes), Bedrock <c>-v1:0</c>
    /// suffixes, Vertex <c>@date</c> suffixes and dated snapshots (<c>-20251001</c>).
    /// </summary>
    public static string Normalize(string raw, IReadOnlyDictionary<string, Rates>? published = null)
    {
        var model = raw.Trim();
        if (model.StartsWith("anthropic.", StringComparison.OrdinalIgnoreCase))
        {
            model = model["anthropic.".Length..];
        }

        var lastDot = model.LastIndexOf('.');
        if (lastDot >= 0 && model.Contains("claude-", StringComparison.OrdinalIgnoreCase))
        {
            var tail = model[(lastDot + 1)..];
            if (tail.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)) model = tail;
        }

        var at = model.IndexOf('@');
        if (at > 0) model = model[..at];

        model = BedrockVersionSuffix().Replace(model, string.Empty);

        var dated = DateSuffix().Match(model);
        if (dated.Success)
        {
            var undated = model[..dated.Index];
            if (Table.ContainsKey(undated) || published?.ContainsKey(undated) == true) return undated;
        }

        return model;
    }

    public static Rates? Find(
        string model,
        DateTimeOffset? requestTime = null,
        IReadOnlyDictionary<string, Rates>? published = null)
    {
        var key = Normalize(model, published);
        if (requestTime is { } at && at < FullContextStandardPricingCutoff && HistoricalLongContext.TryGetValue(key, out var historical))
        {
            return historical;
        }

        var bundled = Table.GetValueOrDefault(key);
        if (published?.GetValueOrDefault(key) is not { } current)
        {
            return bundled;
        }

        // The page lists only base rates for older models with a long-context tier (Sonnet 4.5), so while
        // the base rates agree, the bundled entry, which has the tier, is the more complete one.
        var tierOmitted = current.Threshold is null
            && bundled?.Threshold is not null
            && (current.Input, current.Output, current.CacheWrite, current.CacheRead)
                == (bundled.Input, bundled.Output, bundled.CacheWrite, bundled.CacheRead);
        return tierOmitted ? bundled : current;
    }

    /// <summary>
    /// Cost of one request in USD, or null when the model is not in the price table.
    /// 1-hour cache writes are billed at their own rate where known, otherwise at twice the input rate;
    /// 5-minute writes at the cache-write rate.
    /// </summary>
    public static decimal? Cost(
        string model,
        long input,
        long cacheRead,
        long cacheWrite,
        long cacheWrite1h,
        long output,
        DateTimeOffset? requestTime = null,
        IReadOnlyDictionary<string, Rates>? published = null)
    {
        if (Find(model, requestTime, published) is not { } rates) return null;

        input = Math.Max(0, input);
        cacheRead = Math.Max(0, cacheRead);
        cacheWrite = Math.Max(0, cacheWrite);
        output = Math.Max(0, output);
        var write1h = Math.Clamp(cacheWrite1h, 0, cacheWrite);
        var write5m = cacheWrite - write1h;

        // Nonnegative components that overflow necessarily exceed any threshold.
        var prompt = SaturatingMath.Add(input, cacheRead, cacheWrite);
        var longContext = rates.Threshold is { } threshold && prompt > threshold;

        var inputRate = longContext ? rates.InputAbove ?? rates.Input : rates.Input;
        var outputRate = longContext ? rates.OutputAbove ?? rates.Output : rates.Output;
        var writeRate = longContext ? rates.CacheWriteAbove ?? rates.CacheWrite : rates.CacheWrite;
        var write1hRate = (longContext ? rates.CacheWrite1hAbove ?? rates.CacheWrite1h : rates.CacheWrite1h) ?? inputRate * 2m;
        var readRate = longContext ? rates.CacheReadAbove ?? rates.CacheRead : rates.CacheRead;

        // decimal holds ~7.9e28, so even long.MaxValue tokens times any rate cannot overflow.
        return input * inputRate
            + cacheRead * readRate
            + write5m * writeRate
            + write1h * write1hRate
            + output * outputRate;
    }

    [GeneratedRegex(@"-v\d+:\d+$")]
    private static partial Regex BedrockVersionSuffix();

    [GeneratedRegex(@"-\d{8}$")]
    private static partial Regex DateSuffix();
}
