using System.Net;
using costats.App.ViewModels;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Claude;

namespace costats.Tests;

public sealed class ClaudePriceListTests : IDisposable
{
    private const string Header = """
        | Model | Base input tokens | 5m cache writes | 1h cache writes | Cache hits and refreshes | Output tokens |
        | :---- | :---- | :---- | :---- | :---- | :---- |

        """;

    // Rows as the page had them on 2026-12-22, plus a made-up future model.
    private const string Page = "# Pricing\n\n| Concept | Details |\n| --- | --- |\n| Claude Opus 5.6 | $1 / MTok |\n\n" + Header + """
        | Claude Opus 9.1 | $6 / MTok | $7.50 / MTok | $15 / MTok | $0.30 / MTok<sup>2</sup> | $30 / MTok |
        | Claude Mythos 5.2 ([limited availability](https://support.claude.com/articles/14604842)) | $8 / MTok | $10 / MTok | $16 / MTok | $0.20 / MTok<sup>1</sup> | $40 / MTok |
        | Claude Sonnet 5 | $2 / MTok<sup>3</sup> | $2.50 / MTok | $4 / MTok | $0.20 / MTok | $10 / MTok<sup>3</sup> |
        | Claude Sonnet 4.5 ([retired, except on Amazon Bedrock (bedrock-runtime)](https://platform.claude.com/docs/en/about-claude/model-deprecations)) | $3 / MTok | $3.75 / MTok | $6 / MTok | $0.30 / MTok | $15 / MTok |
        | Claude Haiku 5.5 (for prompts up to 100,000 tokens) | $0.10 / MTok | $0.125 / MTok | $0.20 / MTok | $0.01 / MTok | $0.50 / MTok |
        | Claude Haiku 5.5 (for prompts over 100,000 tokens) | $0.50 / MTok | $0.625 / MTok | $1 / MTok | $0.05 / MTok | $2.50 / MTok |

        ## Batch processing

        | Model | Batch input | Batch output |
        | --- | --- | --- |
        | Claude Opus 9.1 | $3 / MTok | $15 / MTok |
        """;

    private static readonly DateTimeOffset Now = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "costats-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void ReadsTheModelTable()
    {
        var prices = ClaudePriceListClient.Parse(Page)!;

        Assert.Equal(5, prices.Count);
        Assert.Equal(new ClaudePricing.Rates(6e-6m, 3e-5m, 7.5e-6m, 3e-7m, CacheWrite1h: 1.5e-5m), prices["claude-opus-9-1"]);
        Assert.Equal(8e-6m, prices["claude-mythos-5-2"].Input);
        Assert.Equal(
            new ClaudePricing.Rates(1e-7m, 5e-7m, 1.25e-7m, 1e-8m, 100_000, 5e-7m, 2.5e-6m, 6.25e-7m, 5e-8m, 2e-7m, 1e-6m),
            prices["claude-haiku-5-5"]);
    }

    [Theory]
    [InlineData("| Claude Opus 9 | $6 / MTok | $7.50 / MTok | $12 / MTok | contact us | $30 / MTok |")]
    [InlineData("| Claude Opus 9 | $6 / MTok | $7.50 / MTok | $12 / MTok | $0 / MTok | $30 / MTok |")]
    [InlineData("| Claude Opus 9 | $30 / MTok | $7.50 / MTok | $12 / MTok | $0.60 / MTok | $6 / MTok |")]
    [InlineData("| Claude Opus 9 | $6 / MTok | $30 / MTok |")]
    [InlineData("| Claude Opus 9 (for prompts over 200,000 tokens) | $6 / MTok | $7.50 / MTok | $12 / MTok | $0.60 / MTok | $30 / MTok |")]
    [InlineData("| Claude Opus 9 (small prompts) | $6 / MTok | $7.50 / MTok | $12 / MTok | $0.60 / MTok | $30 / MTok |")]
    [InlineData("| Claude Opus 9 (until May) | $6 / MTok | $7.50 / MTok | $12 / MTok | $0.60 / MTok | $30 / MTok |\n| Claude Opus 9 (from May) | $7 / MTok | $8.75 / MTok | $14 / MTok | $0.70 / MTok | $35 / MTok |")]
    public void LeavesOutRowsItCannotReadForSure(string row)
    {
        var skipped = new List<string>();

        Assert.Null(ClaudePriceListClient.Parse(Header + row, skipped));
        Assert.Equal(["claude-opus-9"], skipped);
    }

    [Fact]
    public void ReportsOnlyTheSkippedRows()
    {
        var skipped = new List<string>();

        Assert.NotNull(ClaudePriceListClient.Parse(Page, skipped));
        Assert.Empty(skipped);

        ClaudePriceListClient.Parse(Page.Replace("| Claude Mythos 5.2 (", "| Claude Mythos Preview ("), skipped);
        Assert.Equal(["Claude Mythos Preview (limited availability)"], skipped);
    }

    [Fact]
    public void PriceDateIsATooltipAndARowOnlyWhenOutdated()
    {
        ProviderReading Read(DateTimeOffset? pricesAt) => ClaudeReadingBuilder.Build(new ClaudeReadingBuilder.Inputs(
            null, false, null, new ClaudeCostReport(ConsumptionDigest.None, [], 0, []), null, null, null, new AppSettings(), Now,
            PricesUpdatedAt: pricesAt));
        DetailRow? Row(DateTimeOffset? pricesAt) => Read(pricesAt).Usage!.Details.SingleOrDefault(d => d.Id == "claude-prices-outdated");

        Assert.Null(Row(null));
        Assert.Null(Row(Now.AddDays(-2)));
        Assert.Equal("5 天未更新", Row(Now.AddDays(-5).AddHours(-1))!.Value);

        Assert.StartsWith("模型价格更新于 2026年12月", ProviderPulseViewModel.FromReading(Read(Now.AddDays(-2)), Now).CostToolTip);
        Assert.Equal("使用内置的模型价格", ProviderPulseViewModel.FromReading(Read(null), Now).CostToolTip);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<!DOCTYPE html><html></html>")]
    public void RejectsOtherPages(string page) => Assert.Null(ClaudePriceListClient.Parse(page));

    [Fact]
    public void PublishedPricesCoverNewModelsAndWinOverBundledOnes()
    {
        var prices = ClaudePriceListClient.Parse(Page)!;

        Assert.Null(ClaudePricing.Cost("claude-opus-9-1", 1_000_000, 0, 0, 0, 0));
        Assert.Equal(6m, ClaudePricing.Cost("claude-opus-9-1-20270101", 1_000_000, 0, 0, 0, 0, published: prices));
        Assert.Equal(7.5m + 15m, ClaudePricing.Cost("claude-opus-9-1", 0, 0, 2_000_000, 1_000_000, 0, published: prices));

        prices["claude-opus-5-6"] = prices["claude-opus-9-1"];
        Assert.Equal(6m, ClaudePricing.Cost("claude-opus-5-6", 1_000_000, 0, 0, 0, 0, published: prices));

        // Not on this page: the bundled price. Sonnet 4.5: the page omits its long-context tier.
        Assert.Equal(5m, ClaudePricing.Cost("claude-opus-4-8", 1_000_000, 0, 0, 0, 0, published: prices));
        Assert.Equal(6m, ClaudePricing.Cost("claude-sonnet-4-5", 1_000_000, 0, 0, 0, 0, published: prices));
    }

    [Fact]
    public async Task ScannerPricesANewModelWithoutRescanning()
    {
        Directory.CreateDirectory(_root);
        var line = $$$$"""{"type":"assistant","timestamp":"{{{{Now.AddHours(-1):O}}}}","requestId":"r","sessionId":"s","message":{"id":"m","model":"claude-opus-9-1","usage":{"input_tokens":1000000,"output_tokens":0}}}""";
        var transcript = Path.Combine(_root, "a.jsonl");
        File.WriteAllText(transcript, line + "\n");
        File.SetLastWriteTimeUtc(transcript, Now.UtcDateTime);
        var scanner = new ClaudeCostScanner(() => [_root], null, TimeZoneInfo.Utc);

        Assert.Equal(["claude-opus-9-1"], (await scanner.ScanAsync(Now, CancellationToken.None)).UnpricedModels);

        var priced = await scanner.ScanAsync(Now, CancellationToken.None, ClaudePriceListClient.Parse(Page));
        Assert.Empty(priced.UnpricedModels);
        Assert.Equal(6m, priced.Digest.RollingWindowCostUsd);
    }

    [Fact]
    public async Task ListIsReusedSavedAndKeptThroughFailures()
    {
        var clock = Now;
        var handler = new StubHandler { Body = Page };
        var client = new ClaudePriceListClient(new HttpClient(handler), _root, () => clock);

        Assert.True((await client.GetAsync([], CancellationToken.None))!.ContainsKey("claude-opus-9-1"));
        clock = Now.AddHours(2);
        await client.GetAsync([], CancellationToken.None);
        Assert.Equal(1, handler.Calls);

        // A model without a price asks again; models gone from the page keep their price.
        handler.Body = Header + "| Claude Opus 9.2 | $5 / MTok | $6.25 / MTok | $10 / MTok | $0.50 / MTok | $25 / MTok |";
        var merged = (await client.GetAsync(["claude-opus-9-2"], CancellationToken.None))!;
        Assert.Equal(2, handler.Calls);
        Assert.True(merged.ContainsKey("claude-opus-9-2") && merged.ContainsKey("claude-opus-9-1"));

        // A page that is not understood keeps the list and waits before asking again.
        clock = Now.AddHours(20);
        handler.Body = "moved";
        Assert.Equal(merged, await client.GetAsync([], CancellationToken.None));
        clock = clock.AddMinutes(1);
        await client.GetAsync(["claude-opus-9-2"], CancellationToken.None);
        Assert.Equal(3, handler.Calls);

        // A restart while offline reads the saved list.
        var restarted = new ClaudePriceListClient(
            new HttpClient(new StubHandler { Status = HttpStatusCode.ServiceUnavailable }), _root, () => clock);
        Assert.Equal(merged, await restarted.GetAsync([], CancellationToken.None));
    }

    [Fact]
    public async Task ANewMissingModelAsksAtOnceThenHourly()
    {
        var clock = Now;
        var handler = new StubHandler { Body = Page };
        var client = new ClaudePriceListClient(new HttpClient(handler), _root, () => clock);
        async Task<int> CallsAfter(TimeSpan wait, params string[] missing)
        {
            clock += wait;
            await client.GetAsync(missing, CancellationToken.None);
            return handler.Calls;
        }

        Assert.Equal(1, await CallsAfter(TimeSpan.Zero));
        Assert.Equal(1, await CallsAfter(TimeSpan.Zero, "claude-a-1")); // the list was read a moment ago
        Assert.Equal(2, await CallsAfter(TimeSpan.FromMinutes(5), "claude-a-1", "claude-b-1"));
        Assert.Equal(2, await CallsAfter(TimeSpan.FromMinutes(5), "claude-a-1", "claude-b-1"));
        Assert.Equal(3, await CallsAfter(TimeSpan.FromMinutes(56), "claude-a-1", "claude-b-1"));

        // When that request fails, it is repeated after the retry delay, not after an hour.
        handler.Status = HttpStatusCode.ServiceUnavailable;
        Assert.Equal(4, await CallsAfter(TimeSpan.FromMinutes(5), "claude-c-1"));
        Assert.Equal(4, await CallsAfter(TimeSpan.FromMinutes(5), "claude-c-1"));
        Assert.Equal(5, await CallsAfter(TimeSpan.FromMinutes(5), "claude-c-1", "claude-d-1"));
        handler.Status = HttpStatusCode.OK;
        Assert.Equal(6, await CallsAfter(TimeSpan.FromMinutes(11), "claude-c-1"));
        Assert.Equal(6, await CallsAfter(TimeSpan.FromMinutes(5), "claude-c-1"));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public string Body { get; set; } = "";

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
        }
    }
}
