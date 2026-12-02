using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace costats.Infrastructure.Claude;

/// <summary>
/// Reads usage from claude.ai with a browser <c>sessionKey</c> cookie the user pasted in Settings.
/// (Automatic browser-cookie import is not offered on Windows: Chromium's app-bound
/// encryption keeps cookies unreadable to other apps.)
/// </summary>
public sealed partial class ClaudeWebClient
{
    private const string BaseUrl = "https://claude.ai/api";
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) costats";

    private readonly HttpClient _http;

    public ClaudeWebClient(HttpClient? http = null)
    {
        _http = http ?? ClaudeHttp.Client;
    }

    /// <summary>Raised when claude.ai rotates the session cookie so the caller can persist it.</summary>
    public event Action<string>? SessionKeyRotated;

    /// <summary>Accepts a raw <c>sk-ant-…</c> value or a full <c>Cookie:</c> header.</summary>
    public static string? ExtractSessionKey(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var text = input.Trim();
        if (text.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
        {
            text = text[7..].Trim();
        }

        if (!text.Contains('='))
        {
            return text.StartsWith("sk-ant-", StringComparison.Ordinal) ? text : null;
        }

        foreach (var part in text.Split(';'))
        {
            var pair = part.Trim();
            var eq = pair.IndexOf('=');
            if (eq > 0 && pair[..eq].Trim() == "sessionKey")
            {
                var value = pair[(eq + 1)..].Trim();
                return value.Length > 0 ? value : null;
            }
        }

        return null;
    }

    public async Task<ClaudeUsageSnapshot> FetchUsageAsync(string sessionKey, CancellationToken cancellationToken)
    {
        var session = new SessionState(sessionKey);
        var now = DateTimeOffset.UtcNow;

        var orgsJson = await GetRequiredAsync("/organizations", session, cancellationToken).ConfigureAwait(false);
        var org = SelectOrganization(orgsJson)
            ?? throw new ClaudeFetchException(ClaudeFetchErrorKind.InvalidResponse, "claude.ai returned no organization for this session.");

        string usageJson;
        try
        {
            usageJson = await GetRequiredAsync($"/organizations/{org.Uuid}/usage?cedar_ember=1", session, cancellationToken).ConfigureAwait(false);
        }
        catch (ClaudeFetchException ex) when (ex.HttpStatus is not null and not 401 and not 429 && ex.Kind != ClaudeFetchErrorKind.CloudflareChallenge)
        {
            // Rejected reset-inventory queries (including plain 403s) retry once without it;
            // 401, 429 and Cloudflare challenges keep their normal handling.
            usageJson = await GetRequiredAsync($"/organizations/{org.Uuid}/usage", session, cancellationToken).ConfigureAwait(false);
        }

        ClaudeUsageParser.ParsedUsage usage;
        try
        {
            usage = ClaudeUsageParser.Parse(usageJson, now);
        }
        catch (JsonException ex)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.InvalidResponse, "claude.ai usage response was not valid JSON.", ex);
        }

        // Optional enrichments run concurrently and never fail the quota fetch.
        var overageTask = GetOptionalAsync($"/organizations/{org.Uuid}/overage_spend_limit", session, cancellationToken);
        var prepaidTask = GetOptionalAsync($"/organizations/{org.Uuid}/prepaid/credits", session, cancellationToken);
        var accountTask = GetOptionalAsync("/account", session, cancellationToken);
        var subscriptionTask = GetOptionalAsync($"/organizations/{org.Uuid}/subscription_details", session, cancellationToken);
        await Task.WhenAll(overageTask, prepaidTask, accountTask, subscriptionTask).ConfigureAwait(false);

        var account = ParseAccount(accountTask.Result, org.Uuid);

        ClaudeExtraUsage? extra = null;
        if (usage.ExtraUsage is { } raw && raw.IsEnabled != false && raw.LimitCents > 0)
        {
            extra = new ClaudeExtraUsage((decimal)raw.UsedCents / 100m, (decimal)raw.LimitCents / 100m, raw.Currency, !usage.HasQuotaWindow);
        }
        else if (ParseOverage(overageTask.Result) is { } overage)
        {
            extra = overage with { IsSpendLimit = !usage.HasQuotaWindow };
        }

        var prepaid = ParsePrepaid(prepaidTask.Result);

        if (!usage.HasQuotaWindow && extra is null && prepaid is null && usage.CloudCredits is null)
        {
            throw new ClaudeFetchException(
                ClaudeFetchErrorKind.QuotaUnavailable,
                "Claude reported no usage limits for this account (Free plans have no session or weekly quota).");
        }

        if (session.Rotated)
        {
            SessionKeyRotated?.Invoke(session.Key);
        }

        return new ClaudeUsageSnapshot
        {
            Source = ClaudeDataSource.Web,
            FetchedAt = now,
            Session = usage.Session,
            Weekly = usage.Weekly,
            ModelWeekly = usage.ModelWeekly,
            ExtraWindows = usage.ExtraWindows,
            ExtraUsage = extra,
            PrepaidBalance = prepaid?.Amount,
            PrepaidCurrency = prepaid?.Currency,
            ResetCredits = usage.ResetCredits,
            CloudCredits = usage.CloudCredits,
            Subscription = ParseSubscription(subscriptionTask.Result),
            Email = account?.Email,
            Organization = org.Name,
            Plan = account?.Plan
        };
    }

    /// <summary>
    /// Billing dates only, for enriching another source's snapshot. Applied only when the
    /// cookie session's account email matches the expected email (no cross-account mixing).
    /// </summary>
    public async Task<ClaudeSubscriptionDates?> FetchSubscriptionAsync(string sessionKey, string expectedEmail, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            var session = new SessionState(sessionKey);
            var accountJson = await GetOptionalAsync("/account", session, cts.Token).ConfigureAwait(false);
            var account = ParseAccount(accountJson, null);
            if (account?.Email is null || !account.Email.Equals(expectedEmail, StringComparison.OrdinalIgnoreCase) || account.OrgUuid is null)
            {
                return null;
            }

            var json = await GetOptionalAsync($"/organizations/{account.OrgUuid}/subscription_details", session, cts.Token).ConfigureAwait(false);
            return ParseSubscription(json);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ClaudeFetchException)
        {
            return null;
        }
    }

    public sealed record Organization(string Uuid, string? Name);

    public sealed record AccountInfo(string? Email, string? Plan, string? OrgUuid);

    public sealed record PrepaidBalance(decimal Amount, string Currency);

    /// <summary>Prefers an org with chat capability, then any non API-only org, then the first.</summary>
    public static Organization? SelectOrganization(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return null;

        var orgs = new List<(Organization Org, HashSet<string> Caps)>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || Str(item, "uuid") is not { Length: > 0 } uuid) continue;
            var caps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (item.TryGetProperty("capabilities", out var c) && c.ValueKind == JsonValueKind.Array)
            {
                foreach (var cap in c.EnumerateArray())
                {
                    if (cap.ValueKind == JsonValueKind.String && cap.GetString() is { } s) caps.Add(s);
                }
            }

            var name = Str(item, "name")?.Trim();
            orgs.Add((new Organization(uuid, string.IsNullOrEmpty(name) ? null : name), caps));
        }

        return orgs.FirstOrDefault(o => o.Caps.Contains("chat")).Org
            ?? orgs.FirstOrDefault(o => !(o.Caps.Count > 0 && o.Caps.All(c => c.Equals("api", StringComparison.OrdinalIgnoreCase)))).Org
            ?? orgs.FirstOrDefault().Org;
    }

    public static ClaudeExtraUsage? ParseOverage(string? json)
    {
        if (json is null) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("is_enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True) return null;
            var raw = ClaudeUsageParser.ParseExtraUsage(root);
            if (raw is null || raw.LimitCents <= 0) return null;
            var currency = Str(root, "currency");
            if (string.IsNullOrWhiteSpace(currency)) return null;
            return new ClaudeExtraUsage((decimal)raw.UsedCents / 100m, (decimal)raw.LimitCents / 100m, currency.Trim().ToUpperInvariant(), false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static PrepaidBalance? ParsePrepaid(string? json)
    {
        if (json is null) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("amount", out var amount) || amount.ValueKind != JsonValueKind.Number) return null;
            var value = amount.GetDouble();
            var currency = Str(root, "currency")?.Trim().ToUpperInvariant();
            if (!double.IsFinite(value) || value < 0 || string.IsNullOrEmpty(currency)) return null;
            return new PrepaidBalance((decimal)value / 100m, currency);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static AccountInfo? ParseAccount(string? json, string? orgUuid)
    {
        if (json is null) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var email = Str(root, "email_address")?.Trim();
            JsonElement? membership = null;
            if (root.TryGetProperty("memberships", out var memberships) && memberships.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in memberships.EnumerateArray())
                {
                    if (m.ValueKind != JsonValueKind.Object) continue;
                    membership ??= m;
                    if (orgUuid is not null && m.TryGetProperty("organization", out var o) && Str(o, "uuid") == orgUuid)
                    {
                        membership = m;
                        break;
                    }
                }
            }

            string? plan = null, memberOrg = null;
            if (membership is { } selected && selected.TryGetProperty("organization", out var org) && org.ValueKind == JsonValueKind.Object)
            {
                plan = ClaudePlan.FromWebAccount(Str(org, "rate_limit_tier"), Str(org, "billing_type"), Str(selected, "seat_tier"));
                memberOrg = Str(org, "uuid");
            }

            return new AccountInfo(string.IsNullOrEmpty(email) ? null : email, plan, memberOrg);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>subscription_details</c>: a scheduled ending (<c>plan_ending_*</c>) takes precedence
    /// over renewal (<c>next_charge_*</c>). Unrecognized shapes yield null, never invented dates.
    /// </summary>
    public static ClaudeSubscriptionDates? ParseSubscription(string? json)
    {
        if (json is null) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var status = Str(root, "status");
            if (status is not ("active" or "trialing" or "canceled")) return null;
            foreach (var key in new[] { "next_charge_at", "next_charge_date", "plan_ending_at", "plan_ending_before" })
            {
                if (!root.TryGetProperty(key, out _)) return null;
            }

            if (!TryBillingDate(root, "plan_ending_at", out var endAt)
                || !TryBillingDate(root, "plan_ending_before", out var endBefore)
                || !TryBillingDate(root, "next_charge_at", out var chargeAt)
                || !TryBillingDate(root, "next_charge_date", out var chargeDate))
            {
                return null;
            }

            var end = endAt ?? endBefore;
            var renew = end is null && status is "active" or "trialing"
                ? chargeAt ?? chargeDate
                : null;
            return end is null && renew is null ? null : new ClaudeSubscriptionDates(renew, end);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryBillingDate(JsonElement root, string key, out ClaudeBillingDate? value)
    {
        value = null;
        var element = root.GetProperty(key);
        if (element.ValueKind == JsonValueKind.Null) return true;
        if (element.ValueKind != JsonValueKind.String) return false;
        var text = element.GetString() ?? string.Empty;
        if (text.Length == 10)
        {
            if (!DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return false;
            value = new ClaudeBillingDate(new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero), true);
            return true;
        }

        if (!ClaudeUsageParser.TryParseIso(text, out var parsed)) return false;
        value = new ClaudeBillingDate(parsed, false);
        return true;
    }

    private async Task<string> GetRequiredAsync(string path, SessionState session, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(path, session, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.OK)
        {
            return body;
        }

        if (IsCloudflareChallenge(response, body))
        {
            throw new ClaudeFetchException(
                ClaudeFetchErrorKind.CloudflareChallenge,
                "claude.ai returned a Cloudflare challenge on this network. Use the OAuth source, or try another network.");
        }

        var status = (int)response.StatusCode;
        throw response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new ClaudeFetchException(
                ClaudeFetchErrorKind.Unauthorized,
                $"claude.ai rejected the session cookie (HTTP {status}). Paste a fresh sessionKey in Settings → claude.ai session.")
            { HttpStatus = status },
            HttpStatusCode.TooManyRequests => new ClaudeFetchException(
                ClaudeFetchErrorKind.RateLimited, "claude.ai is rate limiting usage requests.", retryAfter: ClaudeHttp.RetryAfter(response, DateTimeOffset.UtcNow))
            { HttpStatus = status },
            _ => new ClaudeFetchException(ClaudeFetchErrorKind.Server, $"claude.ai error: HTTP {status}") { HttpStatus = status }
        };
    }

    private async Task<string?> GetOptionalAsync(string path, SessionState session, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await SendAsync(path, session, cts.Token).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.OK
                ? await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false)
                : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (ClaudeFetchException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string path, SessionState session, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + path);
        request.Headers.TryAddWithoutValidation("Cookie", $"sessionKey={session.Key}");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        ClaudeHttp.AcceptJson(request);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.Network, $"claude.ai network error: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.Network, "claude.ai request timed out.", ex);
        }

        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            foreach (var cookie in cookies)
            {
                var match = SetCookieSessionKey().Match(cookie);
                if (match.Success && match.Groups[1].Value is { Length: > 0 } rotated && rotated != session.Key)
                {
                    session.Key = rotated;
                    session.Rotated = true;
                }
            }
        }

        return response;
    }

    private static bool IsCloudflareChallenge(HttpResponseMessage response, string body)
    {
        if (response.Headers.TryGetValues("cf-mitigated", out var values)
            && values.Any(v => v.Trim().Equals("challenge", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return response.StatusCode == HttpStatusCode.Forbidden
            && body.AsSpan(0, Math.Min(body.Length, 64 * 1024)).Contains("Just a moment", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Str(JsonElement element, string key)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    [GeneratedRegex(@"(?i)(?:^|[,\s])sessionKey=([^;,\s]+)")]
    private static partial Regex SetCookieSessionKey();

    private sealed class SessionState(string key)
    {
        public string Key { get; set; } = key;
        public bool Rotated { get; set; }
    }
}
