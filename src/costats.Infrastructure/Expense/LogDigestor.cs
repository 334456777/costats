using System.Text;
using System.Text.Json;
using costats.Core.Pulse;

namespace costats.Infrastructure.Expense;

/// <summary>
/// Parses Codex JSONL session logs and extracts token consumption data.
/// Claude logs are handled by <c>costats.Infrastructure.Claude.ClaudeCostScanner</c>.
/// </summary>
public static class LogDigestor
{
    private const int MaxLineLength = 512 * 1024;
    private const int FileReadBufferSize = 16 * 1024;


    /// <summary>
    /// Digests Codex log files and produces consumption slices.
    /// </summary>
    public static Task<IReadOnlyList<ConsumptionSlice>> DigestCodexLogsAsync(
        DateOnly since,
        DateOnly until,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => DigestCodexLogsCore(since, until, cancellationToken), cancellationToken);
    }

    private static IReadOnlyList<ConsumptionSlice> DigestCodexLogsCore(
        DateOnly since,
        DateOnly until,
        CancellationToken cancellationToken)
    {
        var logDir = GetCodexLogDirectory();
        if (!Directory.Exists(logDir))
            return [];

        var aggregates = new Dictionary<DateOnly, Dictionary<string, SliceAccumulator>>();

        foreach (var file in EnumerateCodexSessionFiles(logDir, since, until))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Each file has its own cumulative totals - don't share across files
            DigestCodexFile(file, since, until, aggregates, cancellationToken);
        }

        return BuildAggregatedSlices(aggregates);
    }

    private static void DigestCodexFile(
        string filePath,
        DateOnly since,
        DateOnly until,
        Dictionary<DateOnly, Dictionary<string, SliceAccumulator>> aggregates,
        CancellationToken cancellationToken)
    {
        string? currentModel = null;
        // Track cumulative totals per file (each file is a session)
        long prevInput = 0, prevCached = 0, prevOutput = 0;

        try
        {
            foreach (var line in ReadLines(filePath, cancellationToken))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                // Quick pre-filter
                var hasEventMsg = line.Contains("\"type\":\"event_msg\"");
                var hasTurnContext = line.Contains("\"type\":\"turn_context\"");

                if (!hasEventMsg && !hasTurnContext)
                    continue;

                if (hasEventMsg && !line.Contains("\"token_count\""))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;

                    if (!TryGetString(root, "type", out var type))
                        continue;

                    // Extract model from turn context
                    if (type == "turn_context")
                    {
                        if (root.TryGetProperty("payload", out var turnPayload))
                        {
                            if (TryGetString(turnPayload, "model", out var m))
                                currentModel = m;
                            else if (turnPayload.TryGetProperty("info", out var turnInfo) && TryGetString(turnInfo, "model", out var m2))
                                currentModel = m2;
                        }
                        continue;
                    }

                    if (type != "event_msg")
                        continue;

                    if (!TryGetString(root, "timestamp", out var timestamp))
                        continue;

                    var entryDate = ParseDateFromTimestamp(timestamp);
                    if (entryDate is null || entryDate < since || entryDate > until)
                        continue;

                    if (!root.TryGetProperty("payload", out var eventPayload))
                        continue;

                    if (!TryGetString(eventPayload, "type", out var payloadType) || payloadType != "token_count")
                        continue;

                    // Get info object - may be nested under payload.info or directly in payload
                    JsonElement info = default;
                    if (eventPayload.TryGetProperty("info", out var infoEl) && infoEl.ValueKind == JsonValueKind.Object)
                        info = infoEl;
                    else
                        info = eventPayload;

                    var model = TryGetString(info, "model", out var mod) ? mod
                        : TryGetString(info, "model_name", out var mod2) ? mod2
                        : currentModel ?? "gpt-5";

                    // Extract token counts - prefer last_token_usage for incremental, fall back to delta from totals
                    long deltaInput = 0, deltaCached = 0, deltaOutput = 0;

                    if (info.TryGetProperty("last_token_usage", out var last) && last.ValueKind == JsonValueKind.Object)
                    {
                        // Use incremental values directly
                        deltaInput = Math.Max(0, GetLongOrZero(last, "input_tokens"));
                        deltaCached = GetLongOrZero(last, "cached_input_tokens");
                        if (deltaCached == 0) deltaCached = GetLongOrZero(last, "cache_read_input_tokens");
                        deltaOutput = Math.Max(0, GetLongOrZero(last, "output_tokens"));
                    }
                    else if (info.TryGetProperty("total_token_usage", out var totals) && totals.ValueKind == JsonValueKind.Object)
                    {
                        // Calculate delta from cumulative totals
                        var currInput = GetLongOrZero(totals, "input_tokens");
                        var currCached = GetLongOrZero(totals, "cached_input_tokens");
                        if (currCached == 0) currCached = GetLongOrZero(totals, "cache_read_input_tokens");
                        var currOutput = GetLongOrZero(totals, "output_tokens");

                        deltaInput = Math.Max(0, currInput - prevInput);
                        deltaCached = Math.Max(0, currCached - prevCached);
                        deltaOutput = Math.Max(0, currOutput - prevOutput);

                        prevInput = currInput;
                        prevCached = currCached;
                        prevOutput = currOutput;
                    }
                    else
                    {
                        continue;
                    }

                    if (deltaInput == 0 && deltaCached == 0 && deltaOutput == 0)
                        continue;

                    // Cached cannot exceed input
                    deltaCached = Math.Min(deltaCached, deltaInput);

                    var ledger = new TokenLedger
                    {
                        StandardInput = Math.Max(0, deltaInput - deltaCached),
                        CachedInput = Math.Max(0, deltaCached),
                        CacheWriteInput = 0,
                        GeneratedOutput = Math.Max(0, deltaOutput)
                    };

                    var rate = TariffRegistry.FindCodexRate(model);
                    var cost = rate.ComputeCost(ledger);

                    AddAggregate(aggregates, entryDate.Value, model, ledger, cost);
                }
                catch (JsonException)
                {
                    // Skip malformed lines
                }
            }
        }
        catch (IOException)
        {
            // File access error, skip
        }
    }

    private static IReadOnlyList<ConsumptionSlice> BuildAggregatedSlices(
        Dictionary<DateOnly, Dictionary<string, SliceAccumulator>> aggregates)
    {
        var grouped = aggregates
            .SelectMany(day =>
                day.Value.Select(model =>
                {
                    var accumulator = model.Value;
                    return new ConsumptionSlice
                    {
                        Period = day.Key,
                        ModelIdentifier = model.Key,
                        Tokens = accumulator.ToTokenLedger(),
                        ComputedCostUsd = accumulator.Cost
                    };
                }))
            .OrderByDescending(s => s.Period)
            .ThenBy(s => s.ModelIdentifier, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return grouped;
    }

    private static void AddAggregate(
        Dictionary<DateOnly, Dictionary<string, SliceAccumulator>> aggregates,
        DateOnly period,
        string modelIdentifier,
        TokenLedger ledger,
        decimal cost)
    {
        if (!aggregates.TryGetValue(period, out var byModel))
        {
            byModel = new Dictionary<string, SliceAccumulator>(StringComparer.OrdinalIgnoreCase);
            aggregates[period] = byModel;
        }

        if (!byModel.TryGetValue(modelIdentifier, out var accumulator))
        {
            accumulator = new SliceAccumulator();
        }

        accumulator.StandardInput = SaturatingMath.Add(accumulator.StandardInput, ledger.StandardInput);
        accumulator.CachedInput = SaturatingMath.Add(accumulator.CachedInput, ledger.CachedInput);
        accumulator.CacheWriteInput = SaturatingMath.Add(accumulator.CacheWriteInput, ledger.CacheWriteInput);
        accumulator.GeneratedOutput = SaturatingMath.Add(accumulator.GeneratedOutput, ledger.GeneratedOutput);
        accumulator.Cost += cost;
        byModel[modelIdentifier] = accumulator;
    }

    private static TokenLedger ToTokenLedger(SliceAccumulator accumulator)
    {
        return new TokenLedger
        {
            StandardInput = accumulator.StandardInput,
            CachedInput = accumulator.CachedInput,
            CacheWriteInput = accumulator.CacheWriteInput,
            GeneratedOutput = accumulator.GeneratedOutput
        };
    }

    private static IEnumerable<string> ReadLines(string filePath, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(filePath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite,
            Options = FileOptions.SequentialScan,
            BufferSize = FileReadBufferSize
        });
        using var reader = new StreamReader(stream);
        var buffer = new StringBuilder();

        string? line;
        while ((line = ReadLineLimited(reader, buffer)) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.Length == 0)
            {
                continue;
            }

            yield return line;
        }
    }

    private static string GetCodexLogDirectory()
    {
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(codexHome))
            return Path.Combine(codexHome.Trim(), "sessions");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".codex", "sessions");
    }

    private static IEnumerable<string> EnumerateCodexSessionFiles(string baseDir, DateOnly since, DateOnly until)
    {
        if (!Directory.Exists(baseDir))
            yield break;

        // Codex stores sessions in nested date directories: sessions/YYYY/MM/DD/*.jsonl
        for (var date = since; date <= until; date = date.AddDays(1))
        {
            var dayPath = Path.Combine(
                baseDir,
                date.Year.ToString("D4"),
                date.Month.ToString("D2"),
                date.Day.ToString("D2"));

            if (!Directory.Exists(dayPath))
                continue;

            foreach (var file in Directory.EnumerateFiles(dayPath, "*.jsonl"))
            {
                yield return file;
            }
        }
    }

    private static DateOnly? ParseDateFromTimestamp(string timestamp)
    {
        // Fast path: ISO 8601 format "YYYY-MM-DDTHH:MM:SS..."
        if (timestamp.Length >= 10 &&
            timestamp[4] == '-' &&
            timestamp[7] == '-')
        {
            if (int.TryParse(timestamp.AsSpan(0, 4), out var year) &&
                int.TryParse(timestamp.AsSpan(5, 2), out var month) &&
                int.TryParse(timestamp.AsSpan(8, 2), out var day))
            {
                try
                {
                    return new DateOnly(year, month, day);
                }
                catch
                {
                    // Invalid date components
                }
            }
        }

        // Fallback to full parse
        if (DateTimeOffset.TryParse(timestamp, out var dto))
            return DateOnly.FromDateTime(dto.LocalDateTime);

        return null;
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString() ?? string.Empty;
            return !string.IsNullOrEmpty(value);
        }
        value = string.Empty;
        return false;
    }

    private static long GetLongOrZero(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Number)
            return prop.TryGetInt64(out var value) ? Math.Max(0, value) : 0;
        return 0;
    }

    private static string? ReadLineLimited(StreamReader reader, StringBuilder buffer)
    {
        buffer.Clear();
        var overflowed = false;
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

        if (buffer.Length == 0 && !overflowed)
            return null;

        return overflowed ? string.Empty : buffer.ToString();
    }

    private record struct SliceAccumulator
    {
        public long StandardInput { get; set; }
        public long CachedInput { get; set; }
        public long CacheWriteInput { get; set; }
        public long GeneratedOutput { get; set; }
        public decimal Cost { get; set; }

        public TokenLedger ToTokenLedger() => LogDigestor.ToTokenLedger(this);
    }
}
