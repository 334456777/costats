using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace costats.Infrastructure.Claude;

/// <summary>
/// Reads Claude subscription usage through Claude Code's OAuth token
/// (<c>GET https://api.anthropic.com/api/oauth/usage</c>).
/// </summary>
public sealed class ClaudeOAuthClient
{
    private const string BaseUrl = "https://api.anthropic.com";
    private const string BetaHeader = "oauth-2025-04-20";
    private const string FallbackVersion = "2.1.0";
    private static readonly TimeSpan DefaultRateLimitBackoff = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxRateLimitBackoff = TimeSpan.FromHours(1);

    // Rate-limit gates and profile lookups are keyed by token fingerprint, never by the token.
    private static readonly ConcurrentDictionary<string, DateTimeOffset> BlockedUntil = new();
    private static readonly ConcurrentDictionary<string, Task<OAuthProfile?>> ProfileCache = new();

    private readonly HttpClient _http;

    public ClaudeOAuthClient(HttpClient? http = null)
    {
        _http = http ?? ClaudeHttp.Client;
    }

    public sealed record OAuthProfile(string? Email, string? OrganizationName, string? OrganizationUuid);

    public async Task<ClaudeUsageSnapshot> FetchUsageAsync(
        ClaudeCredentials credentials,
        string? claudeVersion,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (!credentials.HasProfileScope)
        {
            throw new ClaudeFetchException(
                ClaudeFetchErrorKind.MissingScope,
                "Claude OAuth token lacks the user:profile scope needed for usage. Sign in with `claude` (a `claude setup-token` token cannot read usage).");
        }

        if (BlockedUntil.TryGetValue(credentials.Fingerprint, out var blocked) && blocked > now)
        {
            throw new ClaudeFetchException(
                ClaudeFetchErrorKind.RateLimited,
                "Claude OAuth usage endpoint is rate limited. Waiting before retrying.",
                retryAfter: blocked);
        }

        var version = NormalizeVersion(claudeVersion) ?? FallbackVersion;

        // The reset-credit inventory query is optional: a 400 or a non-scope 403 retries once
        // without it (and with the legacy user agent) so usage windows still load.
        using var response = await SendAsync(
            $"{BaseUrl}/api/oauth/usage?cedar_ember=1",
            credentials.AccessToken,
            $"claude-cli/{version} (external, cli)",
            cancellationToken).ConfigureAwait(false);

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var final = response;
        HttpResponseMessage? retry = null;
        try
        {
            if (response.StatusCode == HttpStatusCode.BadRequest
                || (response.StatusCode == HttpStatusCode.Forbidden && !body.Contains("user:profile", StringComparison.Ordinal)))
            {
                retry = await SendAsync($"{BaseUrl}/api/oauth/usage", credentials.AccessToken, $"claude-code/{version}", cancellationToken)
                    .ConfigureAwait(false);
                body = await retry.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                final = retry;
            }

            switch (final.StatusCode)
            {
                case HttpStatusCode.OK:
                    BlockedUntil.TryRemove(credentials.Fingerprint, out _);
                    return Map(ClaudeUsageParser.Parse(body, now), credentials, now);

                case HttpStatusCode.Unauthorized:
                    throw new ClaudeFetchException(ClaudeFetchErrorKind.Unauthorized, "Claude OAuth token was rejected. Run `claude` to sign in again.");

                case HttpStatusCode.Forbidden when body.Contains("user:profile", StringComparison.Ordinal):
                    throw new ClaudeFetchException(ClaudeFetchErrorKind.MissingScope, "Claude OAuth token lacks the user:profile scope. Run `claude` to sign in again.");

                case HttpStatusCode.TooManyRequests:
                    var until = ClaudeHttp.RetryAfter(final, now) ?? now + DefaultRateLimitBackoff;
                    if (until - now > MaxRateLimitBackoff) until = now + MaxRateLimitBackoff;
                    BlockedUntil[credentials.Fingerprint] = until;
                    throw new ClaudeFetchException(
                        ClaudeFetchErrorKind.RateLimited,
                        "Claude OAuth usage endpoint is rate limited by Anthropic. It will retry automatically.",
                        retryAfter: until);

                default:
                    throw new ClaudeFetchException(
                        ClaudeFetchErrorKind.Server,
                        $"Claude OAuth error: HTTP {(int)final.StatusCode} {ClaudeHttp.Shorten(body)}".Trim());
            }
        }
        catch (JsonException ex)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.InvalidResponse, "Claude OAuth usage response was not valid JSON.", ex);
        }
        finally
        {
            retry?.Dispose();
        }
    }

    /// <summary>
    /// Account email/organization for display. Looked up once per token; failures are cached
    /// too so a broken profile endpoint never slows down quota refreshes.
    /// </summary>
    public Task<OAuthProfile?> GetProfileAsync(ClaudeCredentials credentials, CancellationToken cancellationToken)
    {
        return ProfileCache.GetOrAdd(credentials.Fingerprint, _ => FetchProfileAsync(credentials.AccessToken));
    }

    private async Task<OAuthProfile?> FetchProfileAsync(string accessToken)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = await SendAsync($"{BaseUrl}/api/oauth/profile", accessToken, $"claude-code/{FallbackVersion}", cts.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return null;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            var root = document.RootElement;
            JsonElement account = default, org = default;
            var hasAccount = root.TryGetProperty("account", out account) && account.ValueKind == JsonValueKind.Object;
            var hasOrg = root.TryGetProperty("organization", out org) && org.ValueKind == JsonValueKind.Object;

            var email = (hasAccount ? FirstString(account, "email_address", "emailAddress", "email") : null)
                ?? FirstString(root, "email_address", "emailAddress", "email");
            var orgName = hasOrg ? FirstString(org, "name") : null;
            var orgUuid = (hasOrg ? FirstString(org, "uuid") : null) ?? FirstString(root, "organization_uuid", "organizationUuid");
            return new OAuthProfile(email, orgName, orgUuid);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string url, string accessToken, string userAgent, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("anthropic-beta", BetaHeader);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        ClaudeHttp.AcceptJson(request);
        try
        {
            return await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.Network, $"Claude OAuth network error: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.Network, "Claude OAuth request timed out.", ex);
        }
    }

    public static ClaudeUsageSnapshot Map(ClaudeUsageParser.ParsedUsage usage, ClaudeCredentials credentials, DateTimeOffset now)
    {
        var plan = ClaudePlan.FromOAuth(credentials.SubscriptionType, credentials.RateLimitTier);

        ClaudeExtraUsage? extra = null;
        if (usage.ExtraUsage is { IsEnabled: true } raw && raw.LimitCents > 0)
        {
            // OAuth extra usage is always reported in cents, including Enterprise spend-only responses.
            var isSpendLimit = !usage.HasQuotaWindow || plan == "Enterprise";
            extra = new ClaudeExtraUsage((decimal)raw.UsedCents / 100m, (decimal)raw.LimitCents / 100m, raw.Currency, isSpendLimit);
        }

        if (!usage.HasQuotaWindow && extra is null && usage.CloudCredits is null)
        {
            throw new ClaudeFetchException(
                ClaudeFetchErrorKind.QuotaUnavailable,
                "Claude reported no usage limits for this account (Free plans have no session or weekly quota).");
        }

        return new ClaudeUsageSnapshot
        {
            Source = ClaudeDataSource.OAuth,
            FetchedAt = now,
            Session = usage.Session,
            Weekly = usage.Weekly,
            ModelWeekly = usage.ModelWeekly,
            ExtraWindows = usage.ExtraWindows,
            ExtraUsage = extra,
            ResetCredits = usage.ResetCredits,
            CloudCredits = usage.CloudCredits,
            Plan = plan
        };
    }

    private static string? NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var token = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
        return token.Length == 0 ? null : token;
    }

    private static string? FirstString(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString()?.Trim() is { Length: > 0 } text)
            {
                return text;
            }
        }

        return null;
    }
}
