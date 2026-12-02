using System.Text.Json;
using costats.Core.Pulse;

namespace costats.Infrastructure.Claude;

/// <summary>
/// Polls the Statuspage.io summary at status.claude.com for incident indicators.
/// Results are cached for five minutes and failures never block usage refreshes.
/// </summary>
public sealed class ClaudeStatusPageClient
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ServiceHealth? _cached;

    public ClaudeStatusPageClient(HttpClient? http = null)
    {
        _http = http ?? ClaudeHttp.Client;
    }

    /// <summary>The public status page, also linked from the widget.</summary>
    public static Uri StatusPage { get; } = new("https://status.claude.com/");

    public async Task<ServiceHealth?> GetAsync(CancellationToken cancellationToken)
    {
        if (IsFresh(_cached))
        {
            return _cached;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsFresh(_cached))
            {
                return _cached;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(StatusPage, "api/v2/status.json"));
            ClaudeHttp.AcceptJson(request);
            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return _cached;
            }

            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            _cached = Parse(json, DateTimeOffset.UtcNow) ?? _cached;
            return _cached;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static ServiceHealth? Parse(string json, DateTimeOffset checkedAt)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("status", out var status)
                || status.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var indicator = status.GetStringOrNull("indicator") ?? string.Empty;
            return new ServiceHealth(indicator.Trim().ToLowerInvariant(), checkedAt);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsFresh(ServiceHealth? health)
        => health is not null && DateTimeOffset.UtcNow - health.CheckedAt < CacheTtl;
}
