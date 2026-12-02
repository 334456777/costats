using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace costats.Infrastructure.Claude;

/// <summary>
/// Parses the text Claude Code prints for <c>/usage</c>, e.g.
/// <code>
/// Current session: 2% used · resets Dec 2, 4am (Asia/Tokyo)
/// Current week (all models): 45% used · resets Dec 7, 3am (Asia/Tokyo)
/// Current week (Fable): 0% used · resets Dec 7, 3am (Asia/Tokyo)
/// </code>
/// as well as the panel layout where the percentage and reset sit on the following lines.
/// The "What's contributing to your usage?" insights section is ignored: its percentages
/// are usage shares, not quotas.
/// </summary>
public static partial class ClaudeCliUsageParser
{
    private const string ModelBreakdownUnavailable = "Per-model breakdown unavailable";

    public static ClaudeUsageSnapshot Parse(string text, DateTimeOffset now, TimeZoneInfo? localZone = null)
    {
        var clean = StripAnsi(text).Replace("\r\n", "\n").Replace('\r', '\n');
        var insights = InsightsHeader().Match(clean);
        if (insights.Success)
        {
            clean = clean[..insights.Index];
        }

        var lines = clean.Split('\n').Select(l => l.Trim()).ToList();

        if (FindError(lines) is { } error)
        {
            throw new ClaudeFetchException(ClaudeFetchErrorKind.CliFailed, error);
        }

        ClaudeRateWindow? session = null, weekly = null;
        ClaudeNamedWindow? modelWeekly = null;
        var extra = new List<ClaudeNamedWindow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var label = LabelPattern().Match(line);
            if (!label.Success)
            {
                continue;
            }

            var window = ReadWindow(lines, i, now, localZone);
            if (window is null)
            {
                continue;
            }

            if (label.Groups["session"].Success)
            {
                session ??= window;
                continue;
            }

            var scope = label.Groups["scope"].Success ? label.Groups["scope"].Value.Trim() : string.Empty;
            var scopeSlug = ClaudeUsageParser.Slug(scope);
            if (scope.Length == 0 || IsAllModels(scopeSlug))
            {
                weekly ??= window;
            }
            else if (scopeSlug is "sonnet" or "sonnet-only")
            {
                modelWeekly ??= new ClaudeNamedWindow("claude-weekly-sonnet", "仅 Sonnet", window);
            }
            else if (scopeSlug is "opus" or "opus-only")
            {
                modelWeekly ??= new ClaudeNamedWindow("claude-weekly-opus", "仅 Opus", window);
            }
            else
            {
                var name = Regex.Replace(scope, @"\s+only$", string.Empty, RegexOptions.IgnoreCase);
                var id = $"claude-weekly-scoped-{ClaudeUsageParser.Slug(name)}";
                if (seen.Add(id))
                {
                    extra.Add(new ClaudeNamedWindow(id, $"仅 {name}", window));
                }
            }
        }

        if (session is null && weekly is null && modelWeekly is null && extra.Count == 0)
        {
            if (IsSubscriptionNoticeOnly(clean))
            {
                throw new ClaudeFetchException(
                    ClaudeFetchErrorKind.QuotaUnavailable,
                    "Claude Code 显示此账号没有 5 小时和每周额度（按 API 计费，或由组织统一管理计费）。");
            }

            throw new ClaudeFetchException(ClaudeFetchErrorKind.CliFailed, "在 claude /usage 的输出里找不到用量额度。");
        }

        return new ClaudeUsageSnapshot
        {
            Source = ClaudeDataSource.Cli,
            FetchedAt = now,
            Session = session,
            Weekly = weekly,
            ModelWeekly = modelWeekly,
            ExtraWindows = extra,
            Notice = clean.Contains(ModelBreakdownUnavailable, StringComparison.OrdinalIgnoreCase) ? "暂无按模型细分的额度" : null
        };
    }

    /// <summary>Identity from <c>claude auth status --json</c>.</summary>
    public static (string? Email, string? Organization, string? Plan) ParseAuthStatus(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return default;
            if (root.TryGetProperty("loggedIn", out var loggedIn) && loggedIn.ValueKind == JsonValueKind.False) return default;
            return (Str(root, "email"), Str(root, "orgName"), ClaudePlan.FromCliStatus(Str(root, "subscriptionType"), Str(root, "planTier")));
        }
        catch (JsonException)
        {
            return default;
        }
    }

    /// <summary>
    /// Parses reset descriptions such as "Dec 2, 4am (Asia/Tokyo)", "Dec 23 at 4:00PM",
    /// "4am (Europe/Berlin)" or "in 3h 45m". Returns the next matching instant.
    /// </summary>
    public static DateTimeOffset? ParseResetDate(string? text, DateTimeOffset now, TimeZoneInfo? localZone = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var input = text.Trim();

        var relative = RelativePattern().Match(input);
        if (relative.Success)
        {
            var span = TimeSpan.Zero;
            if (relative.Groups["d"].Success) span += TimeSpan.FromDays(int.Parse(relative.Groups["d"].Value, CultureInfo.InvariantCulture));
            if (relative.Groups["h"].Success) span += TimeSpan.FromHours(int.Parse(relative.Groups["h"].Value, CultureInfo.InvariantCulture));
            if (relative.Groups["m"].Success) span += TimeSpan.FromMinutes(int.Parse(relative.Groups["m"].Value, CultureInfo.InvariantCulture));
            return span > TimeSpan.Zero ? now + span : null;
        }

        var zone = localZone ?? TimeZoneInfo.Local;
        var tzMatch = TimeZoneSuffix().Match(input);
        if (tzMatch.Success)
        {
            if (TryFindZone(tzMatch.Groups[1].Value.Trim(), out var found))
            {
                zone = found;
            }

            input = input[..tzMatch.Index].Trim();
        }

        var m = DatePattern().Match(input);
        if (!m.Success) return null;

        int? month = null;
        if (m.Groups["mon"].Success)
        {
            month = MonthNumber(m.Groups["mon"].Value);
            if (month is null) return null;
        }

        var day = m.Groups["day"].Success ? int.Parse(m.Groups["day"].Value, CultureInfo.InvariantCulture) : (int?)null;
        var hasTime = m.Groups["hour"].Success;
        var hour = hasTime ? int.Parse(m.Groups["hour"].Value, CultureInfo.InvariantCulture) : 0;
        var minute = m.Groups["min"].Success ? int.Parse(m.Groups["min"].Value, CultureInfo.InvariantCulture) : 0;
        if (hasTime && m.Groups["ampm"].Success)
        {
            var pm = m.Groups["ampm"].Value.StartsWith('p') || m.Groups["ampm"].Value.StartsWith('P');
            if (hour is < 1 or > 12) return null;
            hour = hour % 12 + (pm ? 12 : 0);
        }

        if (hour > 23 || minute > 59 || (month is null && !hasTime)) return null;

        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        if (month is not null && day is not null)
        {
            foreach (var year in new[] { localNow.Year, localNow.Year + 1 })
            {
                if (day > DateTime.DaysInMonth(year, month.Value)) continue;
                var candidate = ToInstant(new DateTime(year, month.Value, day.Value, hour, minute, 0), zone);
                // A reset shown moments ago may already be in the past; allow a one-day grace.
                if (candidate >= now - TimeSpan.FromDays(1)) return candidate;
            }

            return null;
        }

        var today = ToInstant(new DateTime(localNow.Year, localNow.Month, localNow.Day, hour, minute, 0), zone);
        return today >= now ? today : today.AddDays(1);
    }

    private static ClaudeRateWindow? ReadWindow(List<string> lines, int labelIndex, DateTimeOffset now, TimeZoneInfo? zone)
    {
        double? used = null;
        string? reset = null;

        // The label line itself, then up to three continuation lines until the next label.
        for (var j = labelIndex; j < Math.Min(lines.Count, labelIndex + 4); j++)
        {
            var line = j == labelIndex ? AfterLabel(lines[j]) : lines[j];
            if (j > labelIndex && LabelPattern().IsMatch(lines[j])) break;

            if (used is null)
            {
                var pct = PercentPattern().Match(line);
                if (pct.Success && double.TryParse(pct.Groups["v"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                {
                    var kind = pct.Groups["kind"].Value.ToLowerInvariant();
                    used = Math.Clamp(kind is "left" or "remaining" or "available" ? 100 - value : value, 0, 100);
                    line = line[(pct.Index + pct.Length)..];
                }
            }

            if (reset is null)
            {
                var r = ResetPattern().Match(line);
                if (r.Success)
                {
                    reset = r.Groups[1].Value.Trim().TrimEnd('.', '·').Trim();
                }
                else if (j > labelIndex && used is not null && LooksLikeDate(line))
                {
                    reset = line.Trim();
                }
            }
        }

        if (used is null) return null;
        var resetsAt = ParseResetDate(reset, now, zone);
        return new ClaudeRateWindow(used.Value, resetsAt, reset is null ? null : $"重置时间：{reset}");
    }

    private static string AfterLabel(string line)
    {
        var match = LabelPattern().Match(line);
        return match.Success ? line[(match.Index + match.Length)..] : line;
    }

    private static bool LooksLikeDate(string line)
        => line.Length is > 0 and < 60 && DatePattern().IsMatch(TimeZoneSuffix().Replace(line, string.Empty).Trim());

    private static string? FindError(List<string> lines)
    {
        foreach (var line in lines)
        {
            if (line.Contains("OAuth token has expired", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Please run /login", StringComparison.OrdinalIgnoreCase))
            {
                return "Claude Code 登录已过期，请运行 claude 并执行 /login 重新登录。";
            }

            if (line.StartsWith("Invalid API key", StringComparison.OrdinalIgnoreCase))
            {
                return "Claude Code 使用的 API 密钥无效。";
            }

            if (line.Contains("Failed to load usage data", StringComparison.OrdinalIgnoreCase))
            {
                return "Claude 命令行无法加载用量数据。";
            }
        }

        return null;
    }

    private static bool IsSubscriptionNoticeOnly(string text)
    {
        var normalized = text.ToLowerInvariant();
        return !normalized.Contains("current session") && !normalized.Contains("current week")
            && (normalized.Contains("subscription") || normalized.Contains("api usage") || normalized.Contains("billing"));
    }

    private static bool IsAllModels(string slug)
        => slug is "all-models" or "all-model" || (slug.StartsWith("all-mod", StringComparison.Ordinal) && slug.Length <= 11);

    private static DateTimeOffset ToInstant(DateTime local, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified)) unspecified = unspecified.AddHours(1);
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified)).ToUniversalTime();
    }

    private static bool TryFindZone(string id, out TimeZoneInfo zone)
    {
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            zone = TimeZoneInfo.Local;
            return false;
        }
    }

    private static int? MonthNumber(string name)
    {
        var key = name.Length >= 3 ? name[..3].ToLowerInvariant() : name.ToLowerInvariant();
        return key switch
        {
            "jan" => 1, "feb" => 2, "mar" => 3, "apr" => 4, "may" => 5, "jun" => 6,
            "jul" => 7, "aug" => 8, "sep" => 9, "oct" => 10, "nov" => 11, "dec" => 12,
            _ => null
        };
    }

    public static string StripAnsi(string text) => AnsiPattern().Replace(text, string.Empty);

    private static string? Str(JsonElement element, string key)
        => element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } s
            ? s
            : null;

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])")]
    private static partial Regex AnsiPattern();

    [GeneratedRegex(@"(?im)^\s*What'?s contributing")]
    private static partial Regex InsightsHeader();

    [GeneratedRegex(@"(?i)^\s*current\s*(?:(?<session>session)|week(?:\s*\((?<scope>[^)]*)\))?)\s*[:·\-]?")]
    private static partial Regex LabelPattern();

    [GeneratedRegex(@"(?i)(?<v>\d{1,3}(?:\.\d+)?)\s*%\s*(?<kind>used|left|remaining|available)?")]
    private static partial Regex PercentPattern();

    [GeneratedRegex(@"(?i)\bresets?\s*(?:at|on)?\s*(.+)$")]
    private static partial Regex ResetPattern();

    [GeneratedRegex(@"\(([A-Za-z_]+(?:/[A-Za-z0-9_+\-]+)+|UTC|GMT)\)\s*$")]
    private static partial Regex TimeZoneSuffix();

    [GeneratedRegex(@"(?i)^\s*(?:in\s+)?(?:(?<d>\d+)\s*d(?:ays?)?)?\s*(?:(?<h>\d+)\s*h(?:ours?|rs?)?)?\s*(?:(?<m>\d+)\s*m(?:in(?:utes?)?)?)?\s*$")]
    private static partial Regex RelativePattern();

    [GeneratedRegex(@"(?i)^(?:(?<mon>jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\.?\s+(?<day>\d{1,2})(?:st|nd|rd|th)?)?\s*,?\s*(?:at\s+)?(?:(?<hour>\d{1,2})(?::(?<min>\d{2}))?\s*(?<ampm>am|pm|a\.m\.|p\.m\.)?)?\s*$")]
    private static partial Regex DatePattern();
}
