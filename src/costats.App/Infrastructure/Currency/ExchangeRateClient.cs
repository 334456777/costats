using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using costats.Core.Pulse;
using Serilog;

namespace costats.Infrastructure.Currency;

/// <summary>
/// The US dollar's rate to one currency, from the European Central Bank's daily reference rates through the
/// Frankfurter API (<c>api.frankfurter.dev</c>: no key, and nothing about the user is sent). A rate is reused
/// for 12 hours, since the ECB publishes once per working day, and is kept on disk, so after a restart or a
/// failed request the last published rate is still used, for up to 14 days. Failures never throw.
/// </summary>
public sealed class ExchangeRateClient
{
    private static readonly ILogger Logger = Log.ForContext<ExchangeRateClient>();

    private static readonly TimeSpan Ttl = TimeSpan.FromHours(12);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private readonly string _currency;
    private readonly HttpClient _http;
    private readonly string _cachePath;
    private readonly Func<DateTimeOffset> _now;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CachedRate? _cached;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;
    private bool _restored;

    /// <param name="currency">ISO code of the currency to convert dollars to, e.g. "JPY".</param>
    /// <param name="cacheDirectory">Where the last rate is kept; defaults to <c>%LOCALAPPDATA%\costats\cache</c>.</param>
    public ExchangeRateClient(string currency, HttpClient? http = null, string? cacheDirectory = null, Func<DateTimeOffset>? now = null)
    {
        _currency = currency.Trim().ToUpperInvariant();
        _http = http ?? SharedClient;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        var directory = cacheDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "costats", "cache");
        _cachePath = Path.Combine(directory, $"exchange-rate-usd-{_currency.ToLowerInvariant()}.json");
    }

    /// <summary>The rate this instance last obtained, without asking for a new one; null when none is usable.</summary>
    public ExchangeRate? Last => Usable(_cached);

    /// <summary>The current rate: the cached one while it is fresh, otherwise a new one, otherwise the last usable one.</summary>
    public async Task<ExchangeRate?> GetAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Restore();
            var now = _now();
            if ((_cached is { } cached && now - cached.FetchedAt < Ttl) || now < _retryAfter)
            {
                return Usable(_cached);
            }

            var rate = await FetchAsync(cancellationToken).ConfigureAwait(false);
            if (rate is null)
            {
                _retryAfter = now + RetryDelay;
                return Usable(_cached);
            }

            _cached = new CachedRate(rate, now);
            Persist(_cached);
            return rate;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Reads Frankfurter's <c>latest</c> answer, e.g. <c>{"amount":1.0,"base":"USD","date":"2026-12-01","rates":{"JPY":159.87}}</c>.
    /// Anything else (another base, a missing or non-positive rate) yields null.
    /// </summary>
    public static ExchangeRate? Parse(string json, string currency)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.GetStringOrNull("base") != "USD"
                || (root.TryGetProperty("amount", out var amount) && !(amount.ValueKind == JsonValueKind.Number && amount.GetDouble() == 1))
                || !DateOnly.TryParseExact(root.GetStringOrNull("date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                || !root.TryGetProperty("rates", out var rates)
                || rates.ValueKind != JsonValueKind.Object
                || !rates.TryGetProperty(currency, out var value)
                || value.ValueKind != JsonValueKind.Number
                || !value.TryGetDecimal(out var unitsPerUsd)
                || unitsPerUsd <= 0)
            {
                return null;
            }

            return new ExchangeRate(currency, unitsPerUsd, date);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<ExchangeRate?> FetchAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(RequestTimeout);
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://api.frankfurter.dev/v1/latest?base=USD&symbols={Uri.EscapeDataString(_currency)}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.TryAddWithoutValidation("User-Agent", "costats");

            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Logger.Information("Exchange rate request failed (HTTP {Status})", (int)response.StatusCode);
                return null;
            }

            var rate = Parse(await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false), _currency);
            if (rate is null)
            {
                Logger.Warning("Exchange rate response was not understood");
            }

            return rate;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            Logger.Information(ex, "Exchange rate unavailable; keeping the last one");
            return null;
        }
    }

    private ExchangeRate? Usable(CachedRate? cached)
        => cached is { } c && c.Rate.Currency == _currency && _now() - c.FetchedAt < MaxAge ? c.Rate : null;

    private void Restore()
    {
        if (_restored) return;
        _restored = true;
        try
        {
            if (File.Exists(_cachePath))
            {
                _cached = JsonSerializer.Deserialize<CachedRate>(File.ReadAllText(_cachePath));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Without the saved rate the next request simply asks again.
        }
    }

    private void Persist(CachedRate cached)
    {
        try
        {
            AtomicFile.Write(_cachePath, stream => JsonSerializer.Serialize(stream, cached));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Debug(ex, "Saving the exchange rate failed");
        }
    }

    internal sealed record CachedRate(ExchangeRate Rate, DateTimeOffset FetchedAt);
}
