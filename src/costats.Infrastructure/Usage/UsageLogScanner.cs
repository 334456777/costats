using System.Globalization;
using System.Text;
using System.Text.Json;
using costats.Core.Pulse;

namespace costats.Infrastructure.Usage;

internal sealed class UsageLogScanner
{
    private readonly TimeSpan _sessionWindow = TimeSpan.FromHours(5);
    private readonly TimeSpan _weeklyWindow = TimeSpan.FromDays(7);
    private const int MaxLineLength = 512 * 1024; // 512 KB cap per line
    private const int FileReadBufferSize = 16 * 1024;

    public Task<UsageLogResult> ScanCodexAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => ScanCodexCore(cancellationToken), cancellationToken);
    }

    private UsageLogResult ScanCodexCore(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var sessionCutoff = now - _sessionWindow;
        var weekCutoff = now - _weeklyWindow;

        var sessionRecent = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var lastTotalsBySession = new Dictionary<string, TokenTotals>(StringComparer.OrdinalIgnoreCase);

        long sessionTokens = 0;
        long weekTokens = 0;
        DateTimeOffset? latest = null;
        string? latestSessionId = null;

        foreach (var file in EnumerateCodexFiles(weekCutoff))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new FileStream(file, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite,
                Options = FileOptions.SequentialScan,
                BufferSize = FileReadBufferSize
            });
            using var reader = new StreamReader(stream);
            string? line;
            string? activeSessionId = null;
            var lineBuffer = new StringBuilder();

            while ((line = ReadLineLimited(reader, lineBuffer)) is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (line.Length == 0)
                {
                    continue;
                }

                if (!line.Contains("\"type\""))
                {
                    continue;
                }

                JsonDocument? doc = null;
                try
                {
                    doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("type", out var typeElement))
                    {
                        continue;
                    }

                    var type = typeElement.GetString();
                    if (string.IsNullOrWhiteSpace(type))
                    {
                        continue;
                    }

                    if (type.Equals("session_meta", StringComparison.OrdinalIgnoreCase))
                    {
                        activeSessionId = TryGetSessionId(root);
                        continue;
                    }

                    if (!type.Equals("event_msg", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!TryGetTimestamp(root, out var timestamp))
                    {
                        continue;
                    }

                    var payload = root.TryGetProperty("payload", out var payloadElement)
                        ? payloadElement
                        : default;
                    if (payload.ValueKind == JsonValueKind.Undefined || payload.ValueKind == JsonValueKind.Null)
                    {
                        continue;
                    }

                    if (!payload.TryGetProperty("type", out var payloadType) ||
                        !string.Equals(payloadType.GetString(), "token_count", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var sessionId = TryGetSessionId(root) ?? activeSessionId ?? "unknown";
                    var tokens = ExtractCodexTokens(payload, lastTotalsBySession, sessionId);
                    if (tokens.Total == 0)
                    {
                        continue;
                    }

                    if (timestamp >= weekCutoff)
                    {
                        weekTokens += tokens.Total;
                    }

                    if (timestamp >= sessionCutoff)
                    {
                        sessionTokens += tokens.Total;
                    }

                    if (latest is null || timestamp > latest)
                    {
                        latest = timestamp;
                        latestSessionId = sessionId;
                    }

                    sessionRecent[sessionId] = timestamp;
                }
                catch (JsonException)
                {
                    continue;
                }
                finally
                {
                    doc?.Dispose();
                }
            }
        }

        // Estimate session start from first session token event
        DateTimeOffset? sessionStart = null;
        if (sessionTokens > 0 && latestSessionId is not null && sessionRecent.TryGetValue(latestSessionId, out var recentTs))
        {
            sessionStart = recentTs.AddMinutes(-30); // Rough estimate
        }

        return new UsageLogResult(
            sessionTokens,
            weekTokens,
            latest,
            sessionStart,
            latestSessionId);
    }

    private static IEnumerable<string> EnumerateCodexFiles(DateTimeOffset oldestRelevant)
    {
        var roots = new List<string>();
        var env = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(env))
        {
            roots.Add(Path.Combine(env.Trim(), "sessions"));
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            roots.Add(Path.Combine(home, ".codex", "sessions"));
        }

        var archived = roots
            .Where(root => root.EndsWith("sessions", StringComparison.OrdinalIgnoreCase))
            .Select(root => Path.Combine(Path.GetDirectoryName(root) ?? root, "archived_sessions"))
            .ToList();

        roots.AddRange(archived);

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories))
            {
                if (File.GetLastWriteTimeUtc(file) < (oldestRelevant - TimeSpan.FromDays(1)).UtcDateTime)
                    continue;
                yield return file;
            }
        }
    }

    private static string? ReadLineLimited(StreamReader reader, StringBuilder buffer)
    {
        buffer.Clear();
        bool overflowed = false;
        int ch;

        while ((ch = reader.Read()) != -1)
        {
            if (ch == '\r')
            {
                if (reader.Peek() == '\n')
                    reader.Read();
                return overflowed ? string.Empty : buffer.ToString();
            }

            if (ch == '\n')
            {
                return overflowed ? string.Empty : buffer.ToString();
            }

            if (!overflowed)
            {
                if (buffer.Length < MaxLineLength)
                {
                    buffer.Append((char)ch);
                }
                else
                {
                    overflowed = true;
                }
            }
        }

        // EOF reached
        if (buffer.Length == 0 && !overflowed)
            return null;

        return overflowed ? string.Empty : buffer.ToString();
    }

    private static TokenTotals ExtractCodexTokens(
        JsonElement payload,
        Dictionary<string, TokenTotals> lastTotalsBySession,
        string sessionId)
    {
        if (!payload.TryGetProperty("info", out var infoElement) ||
            infoElement.ValueKind != JsonValueKind.Object)
        {
            return TokenTotals.Empty;
        }

        if (infoElement.TryGetProperty("total_token_usage", out var totalElement))
        {
            var totals = new TokenTotals(
                input: GetInt(totalElement, "input_tokens"),
                cached: GetInt(totalElement, "cached_input_tokens", "cache_read_input_tokens"),
                output: GetInt(totalElement, "output_tokens"));

            if (lastTotalsBySession.TryGetValue(sessionId, out var previous))
            {
                lastTotalsBySession[sessionId] = totals;
                return totals.Delta(previous);
            }

            lastTotalsBySession[sessionId] = totals;
            return totals;
        }

        if (infoElement.TryGetProperty("last_token_usage", out var lastElement))
        {
            return new TokenTotals(
                input: GetInt(lastElement, "input_tokens"),
                cached: GetInt(lastElement, "cached_input_tokens", "cache_read_input_tokens"),
                output: GetInt(lastElement, "output_tokens"));
        }

        return TokenTotals.Empty;
    }

    private static long GetInt(JsonElement element, string primary, string? secondary = null)
    {
        if (element.TryGetProperty(primary, out var primaryElement) &&
            primaryElement.TryGetInt64(out var primaryValue))
        {
            return primaryValue;
        }

        if (secondary is not null &&
            element.TryGetProperty(secondary, out var secondaryElement) &&
            secondaryElement.TryGetInt64(out var secondaryValue))
        {
            return secondaryValue;
        }

        return 0;
    }

    private static bool TryGetTimestamp(JsonElement element, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (!element.TryGetProperty("timestamp", out var tsElement))
        {
            return false;
        }

        var text = tsElement.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out timestamp);
    }

    private static string? TryGetSessionId(JsonElement element)
    {
        if (element.TryGetProperty("payload", out var payload) &&
            payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("session_id", out var sessionIdElement) &&
            sessionIdElement.GetString() is { Length: > 0 } sessionId)
        {
            return sessionId;
        }

        if (element.TryGetProperty("session_id", out var rootSessionId) &&
            rootSessionId.GetString() is { Length: > 0 } rootId)
        {
            return rootId;
        }

        return null;
    }

    private readonly struct TokenTotals
    {
        public static TokenTotals Empty => new(0, 0, 0);

        public TokenTotals(long input, long cached, long output)
        {
            Input = input;
            Cached = cached;
            Output = output;
        }

        public long Input { get; }
        public long Cached { get; }
        public long Output { get; }
        public long Total => SaturatingMath.Add(Input, Cached, Output);

        public TokenTotals Delta(TokenTotals previous)
        {
            var input = Math.Max(0, Input - previous.Input);
            var cached = Math.Max(0, Cached - previous.Cached);
            var output = Math.Max(0, Output - previous.Output);
            return new TokenTotals(input, cached, output);
        }

        public TokenTotals Add(TokenTotals other)
        {
            return new TokenTotals(SaturatingMath.Add(Input, other.Input), SaturatingMath.Add(Cached, other.Cached), SaturatingMath.Add(Output, other.Output));
        }
    }
}

internal readonly record struct UsageLogResult(
    long SessionTokens,
    long WeekTokens,
    DateTimeOffset? LatestTimestamp,
    DateTimeOffset? SessionStart,
    string? LatestSessionId);
