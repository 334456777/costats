using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using costats.Core.Pulse;

namespace costats.Infrastructure.Claude;

public sealed record ClaudeProjectCost(string Project, decimal CostUsd, long Tokens, int Conversations);

public sealed record ClaudeCostReport(
    ConsumptionDigest Digest,
    IReadOnlyList<ClaudeProjectCost> Projects,
    long UnpricedTokens,
    IReadOnlyList<string> UnpricedModels,
    DateTimeOffset? LatestActivity,
    int FilesTracked);

/// <summary>
/// Incremental scanner for Claude Code transcripts (<c>projects/**/*.jsonl</c>).
/// <list type="bullet">
/// <item>Per-file byte offsets: appended transcripts only parse their new tail; replaced or
/// truncated files are reparsed.</item>
/// <item>Streaming chunks share <c>message.id + requestId</c>; the final chunk in a file wins,
/// and across files a parent (non-sidechain) copy is preferred so each response counts once.</item>
/// <item>All counters are 64-bit with saturating sums; oversized JSON numbers clamp instead of
/// throwing, so one bad record can never break the whole report.</item>
/// <item>Costs are computed per request at report time, so pricing fixes apply without rescanning.</item>
/// </list>
/// </summary>
public sealed class ClaudeCostScanner
{
    public const int WindowDays = 30;
    private const int CacheVersion = 1;
    private const int InitialBufferSize = 1 << 20;
    private const int MaxLineBytes = 64 << 20;

    private static readonly byte[] UsageMarker = "\"usage\""u8.ToArray();
    private static readonly byte[] AssistantMarker = "\"assistant\""u8.ToArray();

    private readonly Func<IReadOnlyList<string>> _roots;
    private readonly string? _cachePath;
    private readonly TimeZoneInfo _zone;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, CachedFile>? _files;

    public ClaudeCostScanner(Func<IReadOnlyList<string>> roots, string? cachePath, TimeZoneInfo? zone = null)
    {
        _roots = roots;
        _cachePath = cachePath;
        _zone = zone ?? TimeZoneInfo.Local;
    }

    public static string DefaultCachePath(string cacheKey)
    {
        var safe = string.Concat(cacheKey.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'));
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "costats", "cache", $"claude-cost-{safe}-v{CacheVersion}.json");
    }

    public async Task<ClaudeCostReport> ScanAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ScanCore(now, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private ClaudeCostReport ScanCore(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _zone).DateTime);
        var windowStartLocal = localToday.AddDays(-(WindowDays - 1)).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var windowStart = new DateTimeOffset(windowStartLocal, _zone.GetUtcOffset(windowStartLocal));
        var windowStartMs = windowStart.ToUnixTimeMilliseconds();

        _files ??= LoadCache();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pool = new Dictionary<string, string>(StringComparer.Ordinal);
        var changed = false;

        foreach (var root in _roots())
        {
            foreach (var file in EnumerateTranscripts(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileInfo info;
                try
                {
                    info = new FileInfo(file);
                    if (!info.Exists || info.LastWriteTimeUtc < windowStart.UtcDateTime)
                    {
                        continue;
                    }
                }
                catch (IOException)
                {
                    continue;
                }

                if (!seen.Add(info.FullName))
                {
                    continue;
                }

                changed |= Refresh(info, now, pool, windowStartMs, cancellationToken);
            }
        }

        foreach (var stale in _files.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _files.Remove(stale);
            changed = true;
        }

        if (changed)
        {
            SaveCache();
        }

        return BuildReport(_files, localToday, windowStartMs, now, _zone);
    }

    /// <summary>Brings one file's cached rows up to date. Returns true when the cache changed.</summary>
    private bool Refresh(FileInfo info, DateTimeOffset now, Dictionary<string, string> pool, long windowStartMs, CancellationToken cancellationToken)
    {
        var mtime = info.LastWriteTimeUtc.Ticks;
        var created = info.CreationTimeUtc.Ticks;
        var length = info.Length;
        var settled = now.UtcDateTime - info.LastWriteTimeUtc > TimeSpan.FromMinutes(2);

        if (_files!.TryGetValue(info.FullName, out var cached) && cached.CreatedTicks == created)
        {
            if (cached.Length == length && cached.MtimeTicks == mtime && (cached.Offset == length || !settled))
            {
                return false;
            }

            // Same file identity, grown (or settled with an unterminated tail): parse only the new bytes.
            if (length >= cached.Offset && mtime >= cached.MtimeTicks && cached.Offset > 0)
            {
                // Append: parse only the new tail and let later chunks replace earlier ones.
                var tail = ParseFile(info.FullName, cached.Offset, settled, pool, cancellationToken, out var newOffset);
                cached.Rows = MergeWithinFile(cached.Rows, tail);
                cached.Rows.RemoveAll(r => r.TimestampMs < windowStartMs);
                cached.Offset = newOffset;
                cached.Length = length;
                cached.MtimeTicks = mtime;
                return true;
            }
        }

        var rows = ParseFile(info.FullName, 0, settled, pool, cancellationToken, out var offset);
        rows = MergeWithinFile([], rows);
        rows.RemoveAll(r => r.TimestampMs < windowStartMs);
        _files[info.FullName] = new CachedFile { Length = length, MtimeTicks = mtime, CreatedTicks = created, Offset = offset, Rows = rows };
        return true;
    }

    /// <summary>Within one transcript the final cumulative streaming chunk for a key wins.</summary>
    internal static List<UsageRow> MergeWithinFile(List<UsageRow> existing, List<UsageRow> incoming)
    {
        var result = new List<UsageRow>(existing.Count + incoming.Count);
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in existing.Concat(incoming))
        {
            if (row.Key is { } key && index.TryGetValue(key, out var at))
            {
                result[at] = row;
                continue;
            }

            if (row.Key is { } newKey)
            {
                index[newKey] = result.Count;
            }

            result.Add(row);
        }

        return result;
    }

    internal static List<UsageRow> ParseFile(
        string path,
        long startOffset,
        bool includeUnterminatedTail,
        Dictionary<string, string> pool,
        CancellationToken cancellationToken,
        out long endOffset)
    {
        var rows = new List<UsageRow>();
        endOffset = startOffset;
        var conversationFallback = ConversationFromPath(path);

        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return rows;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(InitialBufferSize);
        try
        {
            using (stream)
            {
                if (startOffset > stream.Length) startOffset = 0;
                stream.Seek(startOffset, SeekOrigin.Begin);

                var filled = 0;
                var consumedBase = startOffset;
                var skippingOversized = false;

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (filled == buffer.Length)
                    {
                        if (buffer.Length >= MaxLineBytes)
                        {
                            // A single line beyond the cap: drop it and resync at the next newline.
                            consumedBase += filled;
                            filled = 0;
                            skippingOversized = true;
                        }
                        else
                        {
                            var bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                            Buffer.BlockCopy(buffer, 0, bigger, 0, filled);
                            ArrayPool<byte>.Shared.Return(buffer);
                            buffer = bigger;
                        }
                    }

                    var read = stream.Read(buffer, filled, buffer.Length - filled);
                    if (read == 0)
                    {
                        if (filled > 0 && includeUnterminatedTail && !skippingOversized)
                        {
                            ProcessLine(buffer.AsMemory(0, filled), rows, pool, conversationFallback);
                            consumedBase += filled;
                        }

                        break;
                    }

                    var scanFrom = filled;
                    filled += read;
                    var lineStart = 0;
                    var span = buffer.AsSpan(0, filled);
                    var nl = span[scanFrom..].IndexOf((byte)'\n');
                    var position = nl < 0 ? -1 : scanFrom + nl;
                    while (position >= 0)
                    {
                        if (skippingOversized)
                        {
                            skippingOversized = false;
                        }
                        else
                        {
                            ProcessLine(buffer.AsMemory(lineStart, position - lineStart), rows, pool, conversationFallback);
                        }

                        lineStart = position + 1;
                        var next = span[lineStart..].IndexOf((byte)'\n');
                        position = next < 0 ? -1 : lineStart + next;
                    }

                    if (lineStart > 0)
                    {
                        Buffer.BlockCopy(buffer, lineStart, buffer, 0, filled - lineStart);
                        filled -= lineStart;
                        consumedBase += lineStart;
                    }
                }

                endOffset = consumedBase;
            }
        }
        catch (IOException)
        {
            // Keep what was parsed; the offset only advanced past complete lines.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return rows;
    }

    private static void ProcessLine(ReadOnlyMemory<byte> line, List<UsageRow> rows, Dictionary<string, string> pool, string conversationFallback)
    {
        var span = line.Span;
        if (span.IndexOf(UsageMarker) < 0 || span.IndexOf(AssistantMarker) < 0)
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            if (TryReadRow(document.RootElement, pool, conversationFallback) is { } row)
            {
                rows.Add(row);
            }
        }
        catch (JsonException)
        {
            // Malformed or partially written line.
        }
    }

    internal static UsageRow? TryReadRow(JsonElement root, Dictionary<string, string> pool, string conversationFallback)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (Str(root, "type") != "assistant") return null;
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return null;
        if (!message.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return null;

        var model = Str(message, "model");
        if (string.IsNullOrWhiteSpace(model) || model == "<synthetic>") return null;
        if (!ClaudeUsageParser.TryParseIso(Str(root, "timestamp"), out var timestamp)) return null;

        var input = Count(usage, "input_tokens");
        var cacheRead = Count(usage, "cache_read_input_tokens");
        var cacheWrite = Count(usage, "cache_creation_input_tokens");
        var output = Count(usage, "output_tokens");
        long cacheWrite1h = 0;
        if (usage.TryGetProperty("cache_creation", out var creation) && creation.ValueKind == JsonValueKind.Object)
        {
            cacheWrite1h = Count(creation, "ephemeral_1h_input_tokens");
            var write5m = Count(creation, "ephemeral_5m_input_tokens");
            // Some records only carry the split; never let the total fall below its parts.
            cacheWrite = Math.Max(cacheWrite, SaturatingMath.Add(cacheWrite1h, write5m));
        }

        if (input == 0 && cacheRead == 0 && cacheWrite == 0 && output == 0) return null;

        var messageId = Str(message, "id");
        var requestId = Str(root, "requestId") ?? Str(root, "request_id");
        var sessionId = Str(root, "sessionId") ?? Str(root, "session_id");
        string? key = null;
        if (!string.IsNullOrEmpty(messageId) && !string.IsNullOrEmpty(requestId))
        {
            key = $"{messageId}|{requestId}";
        }
        else if (!string.IsNullOrEmpty(messageId) && !string.IsNullOrWhiteSpace(sessionId))
        {
            key = $"s|{sessionId}|{messageId}";
        }

        return new UsageRow
        {
            Key = key,
            TimestampMs = timestamp.ToUnixTimeMilliseconds(),
            Model = Intern(pool, model.Trim()),
            Input = input,
            CacheRead = cacheRead,
            CacheWrite = cacheWrite,
            CacheWrite1h = cacheWrite1h,
            Output = output,
            Conversation = Intern(pool, string.IsNullOrWhiteSpace(sessionId) ? conversationFallback : sessionId),
            Project = Str(root, "cwd") is { Length: > 0 } cwd ? Intern(pool, cwd) : null,
            Sidechain = root.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True
        };
    }

    internal static ClaudeCostReport BuildReport(
        IReadOnlyDictionary<string, CachedFile> files,
        DateOnly localToday,
        long windowStartMs,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        // Cross-file dedupe: copies of one response (resumed sessions, sidechains) count once.
        var chosen = new Dictionary<string, UsageRow>(StringComparer.Ordinal);
        var unkeyed = new List<UsageRow>();
        foreach (var (_, file) in files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var row in file.Rows)
            {
                if (row.TimestampMs < windowStartMs) continue;
                if (row.Key is null)
                {
                    unkeyed.Add(row);
                }
                else if (!chosen.TryGetValue(row.Key, out var existing) || (existing.Sidechain && !row.Sidechain))
                {
                    chosen[row.Key] = row;
                }
            }
        }

        var slices = new Dictionary<(DateOnly Day, string Model), SliceAccumulator>();
        var conversationProject = new Dictionary<string, ProjectCandidate>(StringComparer.Ordinal);
        var conversationCost = new Dictionary<string, (decimal Cost, long Tokens)>(StringComparer.Ordinal);
        var unpricedModels = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        long unpricedTokens = 0;
        long latestMs = 0;

        foreach (var row in chosen.Values.Concat(unkeyed))
        {
            var instant = DateTimeOffset.FromUnixTimeMilliseconds(row.TimestampMs);
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
            if (day > localToday) day = localToday;

            var model = ClaudePricing.Normalize(row.Model);
            var cost = ClaudePricing.Cost(row.Model, row.Input, row.CacheRead, row.CacheWrite, row.CacheWrite1h, row.Output, instant);
            var tokens = SaturatingMath.Add(row.Input, row.CacheRead, row.CacheWrite, row.Output);
            if (cost is null)
            {
                unpricedModels.Add(model);
                unpricedTokens = SaturatingMath.Add(unpricedTokens, tokens);
            }

            var slice = slices.GetValueOrDefault((day, model));
            slice.Add(row, cost ?? 0m);
            slices[(day, model)] = slice;

            latestMs = Math.Max(latestMs, row.TimestampMs);

            // A conversation's project is its first working directory, preferring parent transcripts.
            var conv = row.Conversation ?? "unknown";
            var candidate = new ProjectCandidate(row.Project, !row.Sidechain, row.TimestampMs);
            if (!conversationProject.TryGetValue(conv, out var current) || candidate.IsBetterThan(current))
            {
                conversationProject[conv] = candidate;
            }

            var convTotals = conversationCost.GetValueOrDefault(conv);
            conversationCost[conv] = (convTotals.Cost + (cost ?? 0m), SaturatingMath.Add(convTotals.Tokens, tokens));
        }

        var sliceList = slices
            .Select(s => new ConsumptionSlice
            {
                Period = s.Key.Day,
                ModelIdentifier = s.Key.Model,
                Tokens = s.Value.ToLedger(),
                ComputedCostUsd = s.Value.Cost
            })
            .OrderByDescending(s => s.Period)
            .ThenBy(s => s.ModelIdentifier, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var todaySlices = sliceList.Where(s => s.Period == localToday).ToList();
        var digest = sliceList.Count == 0
            ? ConsumptionDigest.None with { ComputedAt = now }
            : new ConsumptionDigest
            {
                TodayTokens = todaySlices.Aggregate(TokenLedger.Empty, (acc, s) => acc.Combine(s.Tokens)),
                TodayCostUsd = todaySlices.Sum(s => s.ComputedCostUsd),
                RollingWindowTokens = sliceList.Aggregate(TokenLedger.Empty, (acc, s) => acc.Combine(s.Tokens)),
                RollingWindowCostUsd = sliceList.Sum(s => s.ComputedCostUsd),
                RollingWindowDays = WindowDays,
                DailyBreakdown = sliceList,
                ComputedAt = now
            };

        var projects = conversationCost
            .GroupBy(c => ProjectName(conversationProject.GetValueOrDefault(c.Key).Project))
            .Select(g => new ClaudeProjectCost(
                g.Key,
                g.Sum(c => c.Value.Cost),
                g.Aggregate(0L, (acc, c) => SaturatingMath.Add(acc, c.Value.Tokens)),
                g.Count()))
            .OrderByDescending(p => p.CostUsd)
            .ThenByDescending(p => p.Tokens)
            .ToList();

        return new ClaudeCostReport(
            digest,
            projects,
            unpricedTokens,
            unpricedModels.ToList(),
            latestMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(latestMs) : null,
            files.Count);
    }

    private static string ProjectName(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return "Unknown project";
        var trimmed = cwd.TrimEnd('\\', '/');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    /// <summary>
    /// Conversation id for rows without <c>sessionId</c>: subagent transcripts fold into their
    /// parent (the directory above <c>subagents/</c>), otherwise the transcript file name.
    /// </summary>
    private static string ConversationFromPath(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir is not null && Path.GetFileName(dir).Equals("subagents", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(dir);
            if (parent is not null) return Path.GetFileName(parent);
        }

        return Path.GetFileNameWithoutExtension(path);
    }

    private static IEnumerable<string> EnumerateTranscripts(string root)
    {
        if (!Directory.Exists(root)) return [];
        try
        {
            return Directory.EnumerateFiles(root, "*.jsonl", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Token count as a non-negative long; huge or fractional numbers clamp instead of throwing.</summary>
    private static long Count(JsonElement element, string key)
    {
        if (!element.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number) return 0;
        if (value.TryGetInt64(out var l)) return SaturatingMath.NonNegative(l);
        var d = value.GetDouble();
        if (!double.IsFinite(d)) return d > 0 ? long.MaxValue : 0;
        return d <= 0 ? 0 : d >= long.MaxValue ? long.MaxValue : (long)d;
    }

    private static string? Str(JsonElement element, string key)
        => element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Intern(Dictionary<string, string> pool, string value)
    {
        if (pool.TryGetValue(value, out var existing)) return existing;
        pool[value] = value;
        return value;
    }

    private Dictionary<string, CachedFile> LoadCache()
    {
        if (_cachePath is null || !File.Exists(_cachePath))
        {
            return new Dictionary<string, CachedFile>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            using var stream = File.OpenRead(_cachePath);
            var cache = JsonSerializer.Deserialize(stream, CostCacheJsonContext.Default.CostCache);
            if (cache?.Version == CacheVersion && cache.Files is not null)
            {
                var pool = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var file in cache.Files.Values)
                {
                    file.Rows ??= [];
                    foreach (var row in file.Rows)
                    {
                        row.Model = Intern(pool, row.Model ?? "unknown");
                        if (row.Conversation is not null) row.Conversation = Intern(pool, row.Conversation);
                        if (row.Project is not null) row.Project = Intern(pool, row.Project);
                    }
                }

                return new Dictionary<string, CachedFile>(cache.Files, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Corrupt or unreadable cache: rebuild from transcripts.
        }

        return new Dictionary<string, CachedFile>(StringComparer.OrdinalIgnoreCase);
    }

    private void SaveCache()
    {
        if (_cachePath is null || _files is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            var temp = _cachePath + ".tmp";
            using (var stream = File.Create(temp))
            {
                JsonSerializer.Serialize(stream, new CostCache { Version = CacheVersion, Files = _files }, CostCacheJsonContext.Default.CostCache);
            }

            File.Move(temp, _cachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The in-memory cache keeps working; the next save retries.
        }
    }

    /// <summary>
    /// A conversation's project is its first known working directory, preferring rows from
    /// the parent transcript over subagent sidechains.
    /// </summary>
    private readonly record struct ProjectCandidate(string? Project, bool FromParent, long TimestampMs)
    {
        public bool IsBetterThan(ProjectCandidate other)
        {
            if ((Project is null) != (other.Project is null)) return Project is not null;
            if (FromParent != other.FromParent) return FromParent;
            return TimestampMs < other.TimestampMs;
        }
    }

    private struct SliceAccumulator
    {
        private long _input, _cacheRead, _cacheWrite, _output;

        public decimal Cost { get; private set; }

        public void Add(UsageRow row, decimal cost)
        {
            _input = SaturatingMath.Add(_input, row.Input);
            _cacheRead = SaturatingMath.Add(_cacheRead, row.CacheRead);
            _cacheWrite = SaturatingMath.Add(_cacheWrite, row.CacheWrite);
            _output = SaturatingMath.Add(_output, row.Output);
            Cost += cost;
        }

        public readonly TokenLedger ToLedger() => new()
        {
            StandardInput = _input,
            CachedInput = _cacheRead,
            CacheWriteInput = _cacheWrite,
            GeneratedOutput = _output
        };
    }
}

public sealed class UsageRow
{
    [JsonPropertyName("k")] public string? Key { get; set; }
    [JsonPropertyName("t")] public long TimestampMs { get; set; }
    [JsonPropertyName("m")] public string Model { get; set; } = "unknown";
    [JsonPropertyName("i")] public long Input { get; set; }
    [JsonPropertyName("r")] public long CacheRead { get; set; }
    [JsonPropertyName("w")] public long CacheWrite { get; set; }
    [JsonPropertyName("h")] public long CacheWrite1h { get; set; }
    [JsonPropertyName("o")] public long Output { get; set; }
    [JsonPropertyName("c")] public string? Conversation { get; set; }
    [JsonPropertyName("p")] public string? Project { get; set; }
    [JsonPropertyName("s")] public bool Sidechain { get; set; }
}

public sealed class CachedFile
{
    [JsonPropertyName("len")] public long Length { get; set; }
    [JsonPropertyName("mt")] public long MtimeTicks { get; set; }
    [JsonPropertyName("ct")] public long CreatedTicks { get; set; }
    [JsonPropertyName("off")] public long Offset { get; set; }
    [JsonPropertyName("rows")] public List<UsageRow> Rows { get; set; } = [];
}

public sealed class CostCache
{
    [JsonPropertyName("v")] public int Version { get; set; }
    [JsonPropertyName("files")] public Dictionary<string, CachedFile>? Files { get; set; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(CostCache))]
internal sealed partial class CostCacheJsonContext : JsonSerializerContext;
