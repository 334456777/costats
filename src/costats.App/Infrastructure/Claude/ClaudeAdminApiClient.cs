using System.Globalization;
using costats.Application;
using System.Net;
using System.Text.Json;
using costats.Core.Pulse;

namespace costats.Infrastructure.Claude;

/// <summary>
/// Claude API organization spend via an Admin API key (<c>sk-ant-admin…</c>):
/// <c>/v1/organizations/cost_report</c> and <c>/v1/organizations/usage_report/messages</c>.
/// </summary>
public sealed class ClaudeAdminApiClient
{
    private const string BaseUrl = "https://api.anthropic.com/v1/organizations";
    private const int DailyBuckets = 31;
    private const int MaxPages = 10;

    private readonly HttpClient _http;

    public ClaudeAdminApiClient(HttpClient? http = null)
    {
        _http = http ?? ClaudeHttp.Client;
    }

    public sealed record DailySpend(DateOnly Day, decimal CostUsd, long Tokens);

    public sealed record WorkspaceSpend(string Name, decimal CostUsd);

    public sealed record AdminSnapshot(
        decimal TodayUsd,
        decimal Last7DaysUsd,
        decimal Last30DaysUsd,
        long Last30DaysTokens,
        IReadOnlyList<DailySpend> Daily,
        IReadOnlyList<WorkspaceSpend>? Workspaces,
        DateTimeOffset FetchedAt);

    public async Task<AdminSnapshot> FetchAsync(string apiKey, bool includeWorkspaces, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var start = today.AddDays(-(DailyBuckets - 1));
        var end = today.AddDays(1);
        var range = $"starting_at={Rfc3339(start)}&ending_at={Rfc3339(end)}&bucket_width=1d&limit={DailyBuckets}";

        var costQuery = range + "&group_by[]=description" + (includeWorkspaces ? "&group_by[]=workspace_id" : string.Empty);
        var costTask = FetchPagesAsync($"{BaseUrl}/cost_report?{costQuery}", apiKey, "cost_report", cancellationToken);
        var usageTask = FetchPagesAsync($"{BaseUrl}/usage_report/messages?{range}&group_by[]=model", apiKey, "messages", cancellationToken);
        await Task.WhenAll(costTask, usageTask).ConfigureAwait(false);

        return Build(costTask.Result, usageTask.Result, today, includeWorkspaces, now);
    }

    /// <summary>Aggregates cost and message-usage pages into daily totals.</summary>
    public static AdminSnapshot Build(
        IReadOnlyList<string> costPages,
        IReadOnlyList<string> usagePages,
        DateOnly today,
        bool includeWorkspaces,
        DateTimeOffset now)
    {
        var cost = new Dictionary<DateOnly, decimal>();
        var tokens = new Dictionary<DateOnly, long>();
        var workspaces = new Dictionary<string, decimal>(StringComparer.Ordinal);

        foreach (var page in costPages)
        {
            foreach (var (day, results) in Buckets(page))
            {
                foreach (var result in results)
                {
                    // `amount` is a decimal string in the lowest USD unit (cents).
                    if (!result.TryGetProperty("amount", out var amountElement)) continue;
                    var amountText = amountElement.ValueKind switch
                    {
                        JsonValueKind.String => amountElement.GetString(),
                        JsonValueKind.Number => amountElement.GetRawText(),
                        _ => null
                    };
                    if (!decimal.TryParse(amountText, NumberStyles.Float, CultureInfo.InvariantCulture, out var cents)) continue;

                    var dollars = cents / 100m;
                    cost[day] = cost.GetValueOrDefault(day) + dollars;
                    if (includeWorkspaces)
                    {
                        var workspace = result.TryGetProperty("workspace_id", out var ws) && ws.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(ws.GetString())
                            ? ws.GetString()!.Trim()
                            : "默认";
                        workspaces[workspace] = workspaces.GetValueOrDefault(workspace) + dollars;
                    }
                }
            }
        }

        foreach (var page in usagePages)
        {
            foreach (var (day, results) in Buckets(page))
            {
                foreach (var result in results)
                {
                    var total = SaturatingMath.Add(
                        Long(result, "uncached_input_tokens"),
                        Long(result, "cache_read_input_tokens"),
                        Long(result, "output_tokens"));
                    if (result.TryGetProperty("cache_creation", out var creation) && creation.ValueKind == JsonValueKind.Object)
                    {
                        total = SaturatingMath.Add(total, Long(creation, "ephemeral_1h_input_tokens"), Long(creation, "ephemeral_5m_input_tokens"));
                    }

                    tokens[day] = SaturatingMath.Add(tokens.GetValueOrDefault(day), total);
                }
            }
        }

        var days = cost.Keys.Union(tokens.Keys).Where(d => d <= today).OrderBy(d => d).ToList();
        var daily = days.Select(d => new DailySpend(d, cost.GetValueOrDefault(d), tokens.GetValueOrDefault(d))).ToList();

        decimal Sum(int n) => daily.Where(d => d.Day > today.AddDays(-n)).Sum(d => d.CostUsd);

        return new AdminSnapshot(
            TodayUsd: cost.GetValueOrDefault(today),
            Last7DaysUsd: Sum(7),
            Last30DaysUsd: Sum(30),
            Last30DaysTokens: daily.Where(d => d.Day > today.AddDays(-30)).Aggregate(0L, (acc, d) => SaturatingMath.Add(acc, d.Tokens)),
            Daily: daily,
            Workspaces: includeWorkspaces && workspaces.Count > 1
                ? workspaces.OrderByDescending(w => w.Value).ThenBy(w => w.Key, StringComparer.Ordinal)
                    .Take(20).Select(w => new WorkspaceSpend(w.Key, w.Value)).ToList()
                : null,
            FetchedAt: now);
    }

    private async Task<IReadOnlyList<string>> FetchPagesAsync(string url, string apiKey, string endpoint, CancellationToken cancellationToken)
    {
        var pages = new List<string>();
        string? nextPage = null;
        for (var i = 0; i < MaxPages; i++)
        {
            var pageUrl = nextPage is null ? url : $"{url}&page={Uri.EscapeDataString(nextPage)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, pageUrl);
            request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            request.Headers.TryAddWithoutValidation("User-Agent", "costats");
            ClaudeHttp.AcceptJson(request);

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new ClaudeFetchException(ClaudeFetchErrorKind.Network, ErrorText.Network("Claude 管理 API", ex), ex);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ClaudeFetchException(ClaudeFetchErrorKind.Network, ErrorText.Timeout("Claude 管理 API"), ex);
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    var status = (int)response.StatusCode;
                    throw response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        ? new ClaudeFetchException(ClaudeFetchErrorKind.Unauthorized, $"管理 API 密钥无效或权限不足（HTTP {status}）。") { HttpStatus = status }
                        : new ClaudeFetchException(ClaudeFetchErrorKind.Server, $"Claude 管理 API 的 {endpoint} 接口返回错误（HTTP {status}）。") { HttpStatus = status };
                }

                pages.Add(body);
                nextPage = NextPage(body);
                if (nextPage is null) break;
            }
        }

        return pages;
    }

    private static string? NextPage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return root.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True
                && root.TryGetProperty("next_page", out var next) && next.ValueKind == JsonValueKind.String
                ? next.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<(DateOnly Day, List<JsonElement> Results)> Buckets(string page)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(page);
        }
        catch (JsonException ex)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.InvalidResponse, "Claude 管理 API 返回的数据无法解析。", ex);
        }

        var buckets = new List<(DateOnly, List<JsonElement>)>();
        using (document)
        {
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return buckets;
            }

            foreach (var bucket in data.EnumerateArray())
            {
                if (!bucket.TryGetProperty("starting_at", out var startElement)
                    || !ClaudeUsageParser.TryParseIso(startElement.GetString(), out var startAt))
                {
                    continue;
                }

                var results = new List<JsonElement>();
                if (bucket.TryGetProperty("results", out var resultArray) && resultArray.ValueKind == JsonValueKind.Array)
                {
                    results.AddRange(resultArray.EnumerateArray().Select(r => r.Clone()));
                }

                buckets.Add((DateOnly.FromDateTime(startAt.UtcDateTime), results));
            }
        }

        return buckets;
    }

    private static long Long(JsonElement element, string key)
    {
        if (!element.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number) return 0;
        if (value.TryGetInt64(out var l)) return SaturatingMath.NonNegative(l);
        var d = value.GetDouble();
        return double.IsFinite(d) && d > 0 ? (d >= long.MaxValue ? long.MaxValue : (long)d) : 0;
    }

    private static string Rfc3339(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00Z";
}
