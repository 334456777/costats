using System.Net;
using costats.App.ViewModels;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Claude;
using costats.Infrastructure.Currency;

namespace costats.Tests;

public sealed class CurrencyDisplayTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly ExchangeRate Yen = new("JPY", 159.87m, new DateOnly(2026, 12, 1));
    private static readonly MoneyFormat InYen = new("JPY", Yen);

    private readonly string _cacheDir = Path.Combine(Path.GetTempPath(), "costats-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_cacheDir))
        {
            Directory.Delete(_cacheDir, recursive: true);
        }
    }

    [Fact]
    public void DollarsAreTheDefault()
    {
        Assert.Equal("$1,254.24", MoneyFormat.Usd.FormatUsd(1254.24m));
        Assert.Null(MoneyFormat.Usd.RateNote);
        Assert.Equal("USD", MoneyFormat.NormalizeCurrency(null));
        Assert.Equal("USD", MoneyFormat.NormalizeCurrency("EUR"));
        Assert.Equal("JPY", MoneyFormat.NormalizeCurrency(" jpy "));
    }

    [Fact]
    public void YenConvertsDollarsAtThePublishedRateInWholeYen()
    {
        Assert.True(InYen.ShowsUsdAsYen);
        Assert.Equal("¥19,263", InYen.FormatUsd(120.49m)); // 19,262.74
        Assert.Equal("¥6", InYen.FormatUsd(0.04m));       // 6.39
        Assert.Equal("¥0", InYen.FormatUsd(0m));
        Assert.Equal("按欧洲央行参考汇率换算：1 美元 = 159.87 日元（2026年12月1日）", InYen.RateNote);
    }

    [Fact]
    public void YenWithoutARateKeepsDollars()
    {
        var noRate = new MoneyFormat("JPY", null);

        Assert.False(noRate.ShowsUsdAsYen);
        Assert.Equal("$120.49", noRate.FormatUsd(120.49m));
        Assert.Equal("尚未取得汇率，金额暂以美元显示。", noRate.RateNote);
    }

    [Fact]
    public void ReportedCurrenciesOtherThanDollarsAreNotConverted()
    {
        Assert.Equal("¥1,500", InYen.Format(1500m, "JPY"));
        Assert.Equal("¥1,500", MoneyFormat.Usd.Format(1500m, "jpy"));
        Assert.Equal("12.00 EUR", InYen.Format(12m, "EUR"));
        Assert.Equal("¥3,997", InYen.Format(25m, "USD"));
    }

    [Fact]
    public void BuilderShowsEveryDollarAmountInYenWhenChosen()
    {
        var settings = new AppSettings { DisplayCurrency = "JPY", ClaudeShowCredits = true };
        var snapshot = new ClaudeUsageSnapshot
        {
            Source = ClaudeDataSource.OAuth,
            FetchedAt = Now,
            ExtraUsage = new ClaudeExtraUsage(25m, 100m, "USD", IsSpendLimit: true),
            CloudCredits = new ClaudeCloudCredits(50m, 10m, 40m, null, IsLocked: false)
        };
        var admin = new ClaudeAdminApiClient.AdminSnapshot(1m, 2m, 3m, 0, [], null, Now);

        var reading = ClaudeReadingBuilder.Build(new ClaudeReadingBuilder.Inputs(
            snapshot, false, null, null, admin, null, null, settings, Now, Yen));

        Assert.Same(Yen, reading.Money.Rate);
        Assert.Equal("¥3,997 / ¥15,987", reading.Usage!.ExtraLanes.Single(l => l.Id == "claude-extra-usage").Spend);
        Assert.Equal("¥160", reading.Usage.Details.Single(d => d.Id == "claude-admin-today").Value);
        Assert.Equal("剩余 ¥6,395 / ¥7,994", reading.Usage.Details.Single(d => d.Id == "claude-cloud-credits").Value);

        // Switching back to dollars needs no new data.
        settings.DisplayCurrency = "USD";
        var dollars = ClaudeReadingBuilder.Build(new ClaudeReadingBuilder.Inputs(
            snapshot, false, null, null, admin, null, null, settings, Now, Yen));
        Assert.Equal("$1.00", dollars.Usage!.Details.Single(d => d.Id == "claude-admin-today").Value);
    }

    [Fact]
    public void WidgetCostAndExtraUsageFollowTheReadingsMoneyFormat()
    {
        var today = new TokenLedger { StandardInput = 1000, CachedInput = 0, GeneratedOutput = 10 };
        var digest = ConsumptionDigest.None with
        {
            TodayTokens = today,
            TodayCostUsd = 120.49m,
            RollingWindowTokens = today,
            RollingWindowCostUsd = 5505.44m
        };
        var usage = new UsagePulse(null, null, [], MonetaryBucket.ForOverageSpend(10m, 50m), digest, []);
        var reading = new ProviderReading(usage, null, "ok") { Money = InYen };

        var view = ProviderPulseViewModel.FromReading(reading, Now);

        Assert.Equal("¥19,263", view.TodayCostText);
        Assert.Equal("¥880,155", view.MonthCostText); // 880,154.69
        Assert.StartsWith("超额用量：¥1,599 / ¥7,994", view.ExtraUsageLabel);
    }

    [Theory]
    [InlineData("""{"amount":1.0,"base":"USD","date":"2026-12-01","rates":{"JPY":159.87}}""", true)]
    [InlineData("""{"base":"USD","date":"2026-12-01","rates":{"JPY":159.87}}""", true)]
    [InlineData("""{"amount":100,"base":"USD","date":"2026-12-01","rates":{"JPY":15987}}""", false)]
    [InlineData("""{"amount":1.0,"base":"EUR","date":"2026-12-01","rates":{"JPY":180.1}}""", false)]
    [InlineData("""{"amount":1.0,"base":"USD","date":"2026-12-01","rates":{"JPY":0}}""", false)]
    [InlineData("""{"amount":1.0,"base":"USD","date":"2026-12-01","rates":{"JPY":"159.87"}}""", false)]
    [InlineData("""{"amount":1.0,"base":"USD","date":"yesterday","rates":{"JPY":159.87}}""", false)]
    [InlineData("""{"amount":1.0,"base":"USD","date":"2026-12-01","rates":{"EUR":0.95}}""", false)]
    [InlineData("""[1,2]""", false)]
    [InlineData("""{ not json""", false)]
    public void ParsesOnlyAUsdBasedRate(string json, bool valid)
    {
        var rate = ExchangeRateClient.Parse(json, "JPY");

        Assert.Equal(valid, rate is not null);
        if (valid)
        {
            Assert.Equal(new ExchangeRate("JPY", 159.87m, new DateOnly(2026, 12, 1)), rate);
        }
    }

    [Fact]
    public async Task RateIsReusedSavedAndKeptThroughFailures()
    {
        var clock = Now;
        var handler = new StubHandler(HttpStatusCode.OK, """{"amount":1.0,"base":"USD","date":"2026-12-01","rates":{"JPY":159.87}}""");
        var client = new ExchangeRateClient("JPY", new HttpClient(handler), _cacheDir, () => clock);

        Assert.Equal(Yen, await client.GetAsync(CancellationToken.None));
        Assert.Equal("base=USD&symbols=JPY", handler.LastRequest!.Query.TrimStart('?'));

        clock = Now.AddHours(1);
        Assert.Equal(Yen, await client.GetAsync(CancellationToken.None));
        Assert.Equal(1, handler.Calls); // fresh for 12 hours

        // A failed request keeps the last rate and waits before asking again.
        clock = Now.AddHours(13);
        handler.Status = HttpStatusCode.ServiceUnavailable;
        Assert.Equal(Yen, await client.GetAsync(CancellationToken.None));
        clock = Now.AddHours(13).AddMinutes(1);
        Assert.Equal(Yen, await client.GetAsync(CancellationToken.None));
        Assert.Equal(2, handler.Calls);

        // A restart reads the saved rate instead of asking.
        var offline = new StubHandler(HttpStatusCode.ServiceUnavailable, "");
        clock = Now.AddHours(2);
        var restarted = new ExchangeRateClient("JPY", new HttpClient(offline), _cacheDir, () => clock);
        Assert.Equal(Yen, await restarted.GetAsync(CancellationToken.None));
        Assert.Equal(0, offline.Calls);

        // A rate older than two weeks is no longer used.
        clock = Now.AddDays(15);
        Assert.Null(await restarted.GetAsync(CancellationToken.None));
        Assert.Null(restarted.Last);
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = status;

        public int Calls { get; private set; }

        public Uri? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastRequest = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(body) });
        }
    }
}
