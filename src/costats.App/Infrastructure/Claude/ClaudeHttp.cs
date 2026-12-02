using System.Net;
using System.Net.Http.Headers;
using costats.Application;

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

    /// <summary>
    /// Sends <paramref name="request"/>. A network failure or a timeout becomes a <see cref="ClaudeFetchException"/>
    /// whose Chinese message names <paramref name="service"/>; cancellation by the caller still throws
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient http,
        HttpRequestMessage request,
        string service,
        CancellationToken cancellationToken)
    {
        try
        {
            return await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.Network, ErrorText.Network(service, ex), ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.Network, ErrorText.Timeout(service), ex);
        }
    }

    public static DateTimeOffset? RetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta && delta >= TimeSpan.Zero)
        {
            return now + delta;
        }

        return header?.Date;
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
