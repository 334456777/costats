using System.Globalization;

namespace costats.Core.Pulse;

/// <summary>A published exchange rate: how many units of <paramref name="Currency"/> one US dollar buys.</summary>
/// <param name="Date">The day the rate was published for.</param>
public sealed record ExchangeRate(string Currency, decimal UnitsPerUsd, DateOnly Date);

/// <summary>
/// How the widget shows money. <paramref name="Currency"/> is the display currency from Settings ("USD" or "JPY").
/// USD amounts are converted to yen only with a published <paramref name="Rate"/>; without one they stay in
/// dollars, never at an invented rate. Amounts reported in another currency are shown as reported.
/// </summary>
public sealed record MoneyFormat(string Currency, ExchangeRate? Rate)
{
    public static MoneyFormat Usd { get; } = new("USD", null);

    /// <summary>The display currency, from the setting's text; anything unknown is USD.</summary>
    public static string NormalizeCurrency(string? value)
        => string.Equals(value?.Trim(), "JPY", StringComparison.OrdinalIgnoreCase) ? "JPY" : "USD";

    /// <summary>True when USD amounts are shown in yen: yen is chosen and a USD→JPY rate is known.</summary>
    public bool ShowsUsdAsYen => Currency == "JPY" && Rate is { Currency: "JPY", UnitsPerUsd: > 0 };

    /// <summary>
    /// The line under the currency choice in Settings: the rate in use, or that dollars are still shown because
    /// no rate is known yet. Null while dollars are chosen.
    /// </summary>
    public string? RateNote => Currency != "JPY"
        ? null
        : ShowsUsdAsYen
            ? $"按欧洲央行参考汇率换算：1 美元 = {Rate!.UnitsPerUsd.ToString("0.##", CultureInfo.InvariantCulture)} 日元（{UsageFormatter.FormatDate(Rate.Date)}）"
            : "尚未取得汇率，金额暂以美元显示。";

    /// <summary>A US-dollar amount in the display currency: "$1,254.24", or "¥200,516" at the known rate.</summary>
    public string FormatUsd(decimal usd)
        => ShowsUsdAsYen ? UsageFormatter.FormatYen(usd * Rate!.UnitsPerUsd) : UsageFormatter.FormatCurrency(usd);

    /// <summary>
    /// An amount in the ISO currency <paramref name="currency"/>: dollars follow the display currency, yen is shown
    /// as yen, and any other currency as reported ("12.00 EUR").
    /// </summary>
    public string Format(decimal amount, string currency) => currency.Trim().ToUpperInvariant() switch
    {
        "USD" => FormatUsd(amount),
        "JPY" => UsageFormatter.FormatYen(amount),
        var code => $"{UsageFormatter.FormatAmount(amount)} {code}"
    };
}
