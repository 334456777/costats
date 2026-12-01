using costats.Infrastructure.Claude;

namespace costats.Tests;

public sealed class ClaudeCostScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "costats-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects;
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public ClaudeCostScannerTests()
    {
        _projects = Path.Combine(_root, "projects");
        Directory.CreateDirectory(Path.Combine(_projects, "C--work-app"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string Line(
        string messageId,
        string? requestId,
        long input,
        long output,
        long cacheRead = 0,
        long cacheWrite = 0,
        string model = "claude-sonnet-4-5-20250929",
        bool sidechain = false,
        string session = "sess-1",
        string cwd = @"C:\work\app",
        DateTimeOffset? at = null,
        string? rawUsage = null)
    {
        var ts = (at ?? Now.AddMinutes(-30)).ToString("O");
        var usage = rawUsage ?? $$"""{"input_tokens":{{input}},"cache_read_input_tokens":{{cacheRead}},"cache_creation_input_tokens":{{cacheWrite}},"output_tokens":{{output}}}""";
        var request = requestId is null ? "" : $"\"requestId\":\"{requestId}\",";
        var cwdJson = cwd.Replace("\\", "\\\\");
        return $$$"""{"type":"assistant","timestamp":"{{{ts}}}",{{{request}}}"sessionId":"{{{session}}}","cwd":"{{{cwdJson}}}","isSidechain":{{{(sidechain ? "true" : "false")}}},"message":{"id":"{{{messageId}}}","model":"{{{model}}}","usage":{{{usage}}}}}""";
    }

    private ClaudeCostScanner Scanner(string? cache = null)
        => new(() => [_projects], cache, TimeZoneInfo.Utc);

    private string Write(string name, params string[] lines)
    {
        var path = Path.Combine(_projects, "C--work-app", name);
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime.AddMinutes(-10));
        return path;
    }

    [Fact]
    public async Task FinalStreamingChunkWinsWithinAFile()
    {
        Write("a.jsonl",
            Line("msg_1", "req_1", input: 10, output: 1),
            Line("msg_1", "req_1", input: 10, output: 50),
            """{"type":"user","message":{"content":"hi"}}""",
            "not json at all");

        var report = await Scanner().ScanAsync(Now, CancellationToken.None);

        Assert.Equal(10, report.Digest.TodayTokens.StandardInput);
        Assert.Equal(50, report.Digest.TodayTokens.GeneratedOutput);
    }

    [Fact]
    public async Task DuplicateAcrossFilesCountsOncePreferringParent()
    {
        Write("parent.jsonl", Line("msg_1", "req_1", input: 100, output: 10));
        Directory.CreateDirectory(Path.Combine(_projects, "C--work-app", "sess-1", "subagents"));
        File.WriteAllText(
            Path.Combine(_projects, "C--work-app", "sess-1", "subagents", "agent-a.jsonl"),
            Line("msg_1", "req_1", input: 100, output: 10, sidechain: true) + "\n" + Line("msg_2", "req_2", input: 5, output: 5, sidechain: true) + "\n");

        var report = await Scanner().ScanAsync(Now, CancellationToken.None);

        Assert.Equal(105, report.Digest.RollingWindowTokens.StandardInput);
        var project = Assert.Single(report.Projects);
        Assert.Equal("app", project.Project);
        Assert.Equal(1, project.Conversations);
    }

    [Fact]
    public async Task OversizedTokenCountsSaturateInsteadOfThrowing()
    {
        Write("huge.jsonl",
            Line("msg_1", "req_1", 0, 0, rawUsage: """{"input_tokens":3000000000,"cache_read_input_tokens":9223372036854775807,"output_tokens":1e30}"""),
            Line("msg_2", "req_2", input: 1, output: 1));

        var report = await Scanner().ScanAsync(Now, CancellationToken.None);

        Assert.Equal(3_000_000_001L, report.Digest.TodayTokens.StandardInput);
        Assert.Equal(long.MaxValue, report.Digest.TodayTokens.CachedInput);
        Assert.Equal(long.MaxValue, report.Digest.TodayTokens.TotalConsumed);
        Assert.True(report.Digest.TodayCostUsd > 0);
    }

    [Fact]
    public async Task AppendedLinesAreParsedIncrementally()
    {
        var cache = Path.Combine(_root, "cache.json");
        var path = Write("a.jsonl", Line("msg_1", "req_1", input: 10, output: 1));
        var scanner = Scanner(cache);
        Assert.Equal(10, (await scanner.ScanAsync(Now, CancellationToken.None)).Digest.TodayTokens.StandardInput);

        // Streaming update of msg_1 plus a new message, appended (an unterminated line stays pending while fresh).
        File.AppendAllText(path, Line("msg_1", "req_1", input: 10, output: 40) + "\n" + Line("msg_2", "req_2", input: 7, output: 3) + "\n" + "{\"partial\":");
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime);

        var report = await scanner.ScanAsync(Now, CancellationToken.None);
        Assert.Equal(17, report.Digest.TodayTokens.StandardInput);
        Assert.Equal(43, report.Digest.TodayTokens.GeneratedOutput);

        // A fresh scanner restores the same totals from the persisted cache.
        var restored = await Scanner(cache).ScanAsync(Now, CancellationToken.None);
        Assert.Equal(17, restored.Digest.TodayTokens.StandardInput);
    }

    [Fact]
    public async Task ReplacedFileIsReparsed()
    {
        var cache = Path.Combine(_root, "cache.json");
        var path = Write("a.jsonl", Line("msg_1", "req_1", input: 10, output: 1));
        var scanner = Scanner(cache);
        await scanner.ScanAsync(Now, CancellationToken.None);

        File.Delete(path);
        File.WriteAllText(path, Line("msg_9", "req_9", input: 4, output: 4) + "\n");
        File.SetCreationTimeUtc(path, Now.UtcDateTime.AddSeconds(5));
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime.AddMinutes(-5));

        var report = await scanner.ScanAsync(Now, CancellationToken.None);
        Assert.Equal(4, report.Digest.TodayTokens.StandardInput);
    }

    [Fact]
    public async Task OldRowsFallOutOfTheWindowAndUnknownModelsAreReported()
    {
        Write("a.jsonl",
            Line("msg_old", "req_old", input: 999, output: 1, at: Now.AddDays(-40)),
            Line("msg_1", "req_1", input: 10, output: 1, model: "claude-unknown-9"));

        var report = await Scanner().ScanAsync(Now, CancellationToken.None);

        Assert.Equal(10, report.Digest.RollingWindowTokens.StandardInput);
        Assert.Equal(11, report.UnpricedTokens);
        Assert.Contains("claude-unknown-9", report.UnpricedModels);
        Assert.Equal(0m, report.Digest.RollingWindowCostUsd);
    }

    [Fact]
    public void LongContextRatesApplyPerRequest()
    {
        // Sonnet 4.5: 150k prompt stays on base rates; 250k prompt switches every token to long-context rates.
        var small = ClaudePricing.Cost("claude-sonnet-4-5", 150_000, 0, 0, 0, 1_000)!.Value;
        Assert.Equal(150_000 * 3e-6m + 1_000 * 1.5e-5m, small);

        var large = ClaudePricing.Cost("claude-sonnet-4-5-20250929", 250_000, 0, 0, 0, 1_000)!.Value;
        Assert.Equal(250_000 * 6e-6m + 1_000 * 2.25e-5m, large);
    }

    [Fact]
    public void OneHourCacheWritesCostTwiceInput()
    {
        var cost = ClaudePricing.Cost("claude-opus-4-6", 0, 0, cacheWrite: 1_000, cacheWrite1h: 400, output: 0, requestTime: Now)!.Value;
        Assert.Equal(600 * 6.25e-6m + 400 * 5e-6m * 2, cost);
    }

    [Fact]
    public void CurrentModelsUseOfficialRates()
    {
        // Opus 5.5: $4 in / $20 out / $0.20 cache read per MTok.
        Assert.Equal(4m + 20m + 0.2m, ClaudePricing.Cost("claude-opus-5-5", 1_000_000, 1_000_000, 0, 0, 1_000_000));
        // Fable 5.2: $8 in, $10 5-minute cache write, $16 1-hour cache write (2x input).
        Assert.Equal(8m + 10m + 16m, ClaudePricing.Cost("claude-fable-5-2", 1_000_000, 0, 2_000_000, 1_000_000, 0));
        // Haiku 5.5 switches tiers above a 100K-token prompt.
        Assert.Equal(100_000 * 1e-7m, ClaudePricing.Cost("claude-haiku-5-5", 100_000, 0, 0, 0, 0));
        Assert.Equal(100_001 * 5e-7m, ClaudePricing.Cost("claude-haiku-5-5", 100_001, 0, 0, 0, 0));
    }

    [Theory]
    [InlineData("anthropic.claude-opus-4-1-20250805-v1:0", "claude-opus-4-1")]
    [InlineData("us.anthropic.claude-sonnet-4-5-20250929-v1:0", "claude-sonnet-4-5")]
    [InlineData("claude-opus-4-5@20251101", "claude-opus-4-5")]
    [InlineData("claude-haiku-4-5-20251001", "claude-haiku-4-5")]
    [InlineData("claude-fable-5", "claude-fable-5")]
    public void NormalizesProviderModelNames(string raw, string expected)
    {
        Assert.Equal(expected, ClaudePricing.Normalize(raw));
        Assert.NotNull(ClaudePricing.Find(raw));
    }
}
