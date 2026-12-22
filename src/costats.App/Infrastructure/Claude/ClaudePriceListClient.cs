using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Serilog;

namespace costats.Infrastructure.Claude;

/// <summary>
/// Model prices from the Markdown version of Anthropic's public pricing page (no key, and nothing about the user
/// is sent), so new models and price changes apply without an app update. The list is reused for 12 hours and
/// kept on disk; when a request fails or the page is not understood, the last list stays in use. Failures never throw.
/// </summary>
public sealed partial class ClaudePriceListClient
{
    private const string PageUrl = "https://platform.claude.com/docs/en/about-claude/pricing.md";

    private static readonly ILogger Logger = Log.ForContext<ClaudePriceListClient>();

    private static readonly TimeSpan Ttl = TimeSpan.FromHours(12);
    private static readonly TimeSpan MissingModelTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan JustAsked = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    // Redirects are followed: the documentation has moved between hosts before, and the request carries no secret.
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 4 << 20
    };

    private readonly HttpClient _http;
    private readonly string _cachePath;
    private readonly Func<DateTimeOffset> _now;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CachedPrices? _cached;
    private readonly HashSet<string> _seenMissing = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;
    private bool _newModelPending;
    private bool _restored;

    /// <param name="cacheDirectory">Where the last list is kept; defaults to <c>%LOCALAPPDATA%\costats\cache</c>.</param>
    public ClaudePriceListClient(HttpClient? http = null, string? cacheDirectory = null, Func<DateTimeOffset>? now = null)
    {
        _http = http ?? SharedClient;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        var directory = cacheDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "costats", "cache");
        _cachePath = Path.Combine(directory, "claude-prices.json");
    }

    /// <summary>When the page was last read successfully; null when it never was.</summary>
    public DateTimeOffset? UpdatedAt => _cached?.FetchedAt;

    /// <summary>The published prices by model id, or null when none were ever read.</summary>
    /// <param name="missingModels">
    /// Models in use that have no price. One seen for the first time asks for the list at once, even during the
    /// delay after a failed request (unless it was asked for within the last minute); after that, a list older
    /// than an hour is asked for again.
    /// </param>
    public async Task<IReadOnlyDictionary<string, ClaudePricing.Rates>?> GetAsync(
        IReadOnlyCollection<string> missingModels,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Restore();
            var now = _now();
            var firstSeen = missingModels.Count(_seenMissing.Add) > 0 && now - _lastAttempt >= JustAsked;
            _newModelPending |= firstSeen;
            var ttl = missingModels.Count > 0 ? MissingModelTtl : Ttl;
            var fresh = !_newModelPending && _cached is { } cached && now - cached.FetchedAt < ttl;
            if (fresh || (now < _retryAfter && !firstSeen))
            {
                return _cached?.Prices;
            }

            _lastAttempt = now;
            var fetched = await FetchAsync(cancellationToken).ConfigureAwait(false);
            if (fetched is null)
            {
                _retryAfter = now + RetryDelay;
                return _cached?.Prices;
            }

            _newModelPending = false;

            // Models the page no longer lists keep their last price: transcripts may still use them.
            var merged = new Dictionary<string, ClaudePricing.Rates>(StringComparer.OrdinalIgnoreCase);
            foreach (var (model, rates) in (_cached?.Prices ?? []).Concat(fetched))
            {
                merged[model] = rates;
            }

            _cached = new CachedPrices(merged, now);
            Persist(_cached);
            return merged;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Reads the page's model table, found by its column headings. "Claude Opus 5.6" becomes <c>claude-opus-5-6</c>,
    /// and a pair of rows "for prompts up to / over N tokens" becomes one entry with a long-context tier.
    /// A model with an unreadable, implausible or ambiguous row is left out rather than guessed.
    /// Null when no model could be read.
    /// </summary>
    /// <param name="skipped">Receives the names or ids of the rows that were left out.</param>
    public static Dictionary<string, ClaudePricing.Rates>? Parse(string markdown, ICollection<string>? skipped = null)
    {
        var rows = new List<Row>();
        var unreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Columns? columns = null;
        foreach (var rawLine in markdown.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('|'))
            {
                if (columns is not null) break;
                continue;
            }

            var cells = line.Trim('|').Split('|').Select(CleanCell).ToArray();
            if (columns is null)
            {
                // The other tables (batch, fast mode, clouds) lack the cache columns.
                columns = Columns.Find(cells);
                continue;
            }

            if (ModelName().Match(cells[0]) is not { Success: true } name)
            {
                if (cells[0].Trim(':', '-', ' ').Length > 0) skipped?.Add(cells[0]);
                continue;
            }

            var id = $"claude-{name.Groups["family"].Value}-{name.Groups["version"].Value.Replace('.', '-')}".ToLowerInvariant();
            if (columns.Read(id, name.Groups["note"].Value, cells) is { } row)
            {
                rows.Add(row);
            }
            else
            {
                unreadable.Add(id);
            }
        }

        var prices = new Dictionary<string, ClaudePricing.Rates>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in rows.GroupBy(r => r.Model).Where(g => !unreadable.Contains(g.Key)))
        {
            if (Combine([.. model]) is { } rates)
            {
                prices[model.Key] = rates;
            }
            else
            {
                unreadable.Add(model.Key);
            }
        }

        foreach (var id in unreadable) skipped?.Add(id);

        return prices.Count > 0 ? prices : null;
    }

    private static ClaudePricing.Rates? Combine(Row[] rows)
    {
        if (rows is [{ Tier: Tier.All } only])
        {
            return only.Rates;
        }

        if (rows.Length == 2
            && rows.FirstOrDefault(r => r.Tier == Tier.UpTo) is { } low
            && rows.FirstOrDefault(r => r.Tier == Tier.Over) is { } high
            && low.Threshold == high.Threshold)
        {
            return low.Rates with
            {
                Threshold = low.Threshold,
                InputAbove = high.Rates.Input,
                OutputAbove = high.Rates.Output,
                CacheWriteAbove = high.Rates.CacheWrite,
                CacheReadAbove = high.Rates.CacheRead,
                CacheWrite1hAbove = high.Rates.CacheWrite1h
            };
        }

        return null;
    }

    /// <summary>Drops footnote marks and link targets: <c>$2 / MTok&lt;sup&gt;3&lt;/sup&gt;</c>, <c>[retired](https://…)</c>.</summary>
    private static string CleanCell(string cell)
        => Link().Replace(Footnote().Replace(cell, string.Empty), "$1").Trim();

    private async Task<Dictionary<string, ClaudePricing.Rates>?> FetchAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, PageUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/markdown"));
            request.Headers.TryAddWithoutValidation("User-Agent", "costats");

            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Logger.Information("Claude price list request failed (HTTP {Status})", (int)response.StatusCode);
                return null;
            }

            var skipped = new List<string>();
            var prices = Parse(await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false), skipped);
            if (prices is null)
            {
                Logger.Warning("Claude price list was not understood; keeping the last one");
            }

            if (skipped.Count > 0)
            {
                Logger.Warning("Claude price list rows not understood and skipped: {Rows}", skipped);
            }

            return prices;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            Logger.Information(ex, "Claude price list unavailable; keeping the last one");
            return null;
        }
    }

    private void Restore()
    {
        if (_restored) return;
        _restored = true;
        try
        {
            if (File.Exists(_cachePath)
                && JsonSerializer.Deserialize<CachedPrices>(File.ReadAllText(_cachePath)) is { Prices: { } prices } saved)
            {
                _cached = saved with { Prices = new Dictionary<string, ClaudePricing.Rates>(prices, StringComparer.OrdinalIgnoreCase) };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
        {
            // Without the saved list the next request simply asks again.
        }
    }

    private void Persist(CachedPrices cached)
    {
        try
        {
            AtomicFile.Write(_cachePath, stream => JsonSerializer.Serialize(stream, cached));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Debug(ex, "Saving the Claude price list failed");
        }
    }

    [GeneratedRegex(@"^Claude (?<family>[A-Za-z]+) (?<version>\d+(\.\d+)*)(\s*\((?<note>.*)\))?$")]
    private static partial Regex ModelName();

    [GeneratedRegex(@"\bprompts (?<bound>up to|over) (?<tokens>[\d,]+) tokens\b", RegexOptions.IgnoreCase)]
    private static partial Regex PromptTier();

    [GeneratedRegex(@"^\$(?<amount>\d+(\.\d+)?)( USD)? / MTok$", RegexOptions.IgnoreCase)]
    private static partial Regex Price();

    [GeneratedRegex(@"<sup>.*?</sup>", RegexOptions.IgnoreCase)]
    private static partial Regex Footnote();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Link();

    private enum Tier
    {
        All,
        UpTo,
        Over
    }

    private sealed record Row(string Model, Tier Tier, long? Threshold, ClaudePricing.Rates Rates);

    private sealed record Columns(int Count, int Input, int Output, int CacheWrite, int CacheWrite1h, int CacheRead)
    {
        public static Columns? Find(string[] headings)
        {
            int Index(params string[] words) => Array.FindIndex(
                headings, h => words.All(w => h.Contains(w, StringComparison.OrdinalIgnoreCase)));

            var columns = new Columns(
                headings.Length,
                Index("input"),
                Index("output"),
                Index("5m", "write"),
                Index("1h", "write"),
                Index("cache", "hit"));
            return columns is { Input: > 0, Output: > 0, CacheWrite: > 0, CacheWrite1h: > 0, CacheRead: > 0 } ? columns : null;
        }

        public Row? Read(string model, string note, string[] cells)
        {
            if (cells.Length != Count
                || PerToken(cells[Input]) is not { } input
                || PerToken(cells[Output]) is not { } output
                || PerToken(cells[CacheWrite]) is not { } write
                || PerToken(cells[CacheWrite1h]) is not { } write1h
                || PerToken(cells[CacheRead]) is not { } read
                || read > input
                || input > output)
            {
                return null;
            }

            var rates = new ClaudePricing.Rates(input, output, write, read, CacheWrite1h: write1h);
            if (PromptTier().Match(note) is { Success: true } tier)
            {
                return long.TryParse(tier.Groups["tokens"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var threshold)
                    ? new Row(model, tier.Groups["bound"].Value.Equals("over", StringComparison.OrdinalIgnoreCase) ? Tier.Over : Tier.UpTo, threshold, rates)
                    : null;
            }

            // Another wording about prompt size would be a tier this code does not know.
            return note.Contains("prompt", StringComparison.OrdinalIgnoreCase) ? null : new Row(model, Tier.All, null, rates);
        }

        private static decimal? PerToken(string cell)
            => Price().Match(cell) is { Success: true } price
                && decimal.TryParse(price.Groups["amount"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var perMillion)
                && perMillion > 0
                    ? perMillion / 1_000_000m
                    : null;
    }

    internal sealed record CachedPrices(Dictionary<string, ClaudePricing.Rates> Prices, DateTimeOffset FetchedAt);
}
