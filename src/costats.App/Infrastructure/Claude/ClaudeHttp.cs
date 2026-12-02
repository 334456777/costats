using System.Net;
using System.Net.Http.Headers;

namespace costats.Infrastructure.Claude;

internal static class ClaudeHttp
{
    /// <summary>
    /// Shared client. Cookies are sent explicitly per request (never stored in a jar) and
    /// redirects are not followed so credentials cannot leak to another host.
    /// </summary>
    public static HttpClient Client { get; } = new(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    public static DateTimeOffset? RetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta && delta >= TimeSpan.Zero)
        {
            return now + delta;
        }

        if (header?.Date is { } date)
        {
            return date;
        }

        return null;
    }

    public static void AcceptJson(HttpRequestMessage request)
    {
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
    }

    public static string Shorten(string? body, int max = 300)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        var cleaned = body.ReplaceLineEndings(" ").Trim();
        return cleaned.Length > max ? cleaned[..max] + "…" : cleaned;
    }
}
