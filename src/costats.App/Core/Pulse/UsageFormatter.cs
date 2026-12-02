using System.Globalization;

namespace costats.Core.Pulse;

/// <summary>Chinese text for durations, resets, pace, money and token counts.</summary>
public static class UsageFormatter
{
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    /// <summary>"2 天 5 小时", "3 小时 53 分钟" or "45 分钟", rounded up to whole minutes.</summary>
    public static string FormatDuration(TimeSpan duration)
    {
        var totalMinutes = Math.Max(1, (int)Math.Ceiling(duration.TotalMinutes));
        var days = totalMinutes / (24 * 60);
        var hours = totalMinutes / 60 % 24;
        var minutes = totalMinutes % 60;

        if (days > 0) return hours > 0 ? $"{days} 天 {hours} 小时" : $"{days} 天";
        if (hours > 0) return minutes > 0 ? $"{hours} 小时 {minutes} 分钟" : $"{hours} 小时";
        return $"{totalMinutes} 分钟";
    }

    /// <summary>Time left until <paramref name="at"/>, like "2 小时 52 分钟", or "即将" when it has passed.</summary>
    public static string TimeLeft(DateTimeOffset at, DateTimeOffset? now = null)
    {
        var left = at - (now ?? DateTimeOffset.UtcNow);
        return left.TotalSeconds < 1 ? "即将" : FormatDuration(left);
    }

    /// <summary>"3 小时 53 分钟后", or "即将" once the moment has passed.</summary>
    public static string Until(DateTimeOffset at, DateTimeOffset? now = null)
    {
        var left = at - (now ?? DateTimeOffset.UtcNow);
        return left.TotalSeconds < 1 ? "即将" : $"{FormatDuration(left)}后";
    }

    /// <summary>
    /// Usage against an even pace: "+36% · 约 1 天后用完" (more than even), "−20% · 能撑到重置" (less),
    /// or "±0%"; null without a pace.
    /// </summary>
    public static string? FormatPace(UsagePace? pace)
    {
        if (pace is null) return null;

        var delta = (int)Math.Round(pace.DeltaPercent);
        var left = delta switch
        {
            > 0 => $"+{delta}%",
            < 0 => $"\u2212{-delta}%",
            _ => "±0%"
        };

        if (pace.WillLastToReset) return $"{left} · 能撑到重置";
        if (pace.EtaUntilExhausted is not { } eta) return left;
        return eta.TotalSeconds < 1 ? $"{left} · 即将用完" : $"{left} · 约 {FormatDuration(eta)}后用完";
    }

    /// <summary>A USD amount like "$0.04" or "$1,254.24".</summary>
    public static string FormatCurrency(decimal amount) => amount.ToString("C2", Us);

    /// <summary>A yen amount in whole yen, like "¥6" or "¥200,516" (yen has no minor unit).</summary>
    public static string FormatYen(decimal amount)
        => "¥" + Math.Round(amount, MidpointRounding.AwayFromZero).ToString("N0", Us);

    /// <summary>An amount with two decimals and thousands separators, like "1,254.24".</summary>
    public static string FormatAmount(decimal amount) => amount.ToString("N2", Us);

    /// <summary>A token count like "9876", "1.5万" or "21.8亿".</summary>
    public static string FormatTokenCount(long tokens) => tokens switch
    {
        >= 100_000_000 => $"{tokens / 100_000_000.0:0.#}亿",
        >= 10_000 => $"{tokens / 10_000.0:0.#}万",
        _ => tokens.ToString(CultureInfo.InvariantCulture)
    };

    /// <summary>"刚刚", "5 分钟前", "3 小时前" or "2 天前".</summary>
    public static string FormatRelativeTime(DateTimeOffset timestamp, DateTimeOffset? now = null)
    {
        var elapsed = (now ?? DateTimeOffset.UtcNow) - timestamp;
        if (elapsed.TotalMinutes < 1) return "刚刚";
        if (elapsed.TotalMinutes < 60) return $"{(int)elapsed.TotalMinutes} 分钟前";
        if (elapsed.TotalHours < 24) return $"{(int)elapsed.TotalHours} 小时前";
        return $"{(int)elapsed.TotalDays} 天前";
    }

    /// <summary>A local date like "2026年12月5日", with "14:30" appended when <paramref name="withTime"/> is set.</summary>
    public static string FormatDate(DateTimeOffset value, bool withTime)
        => value.ToString(withTime ? "yyyy年M月d日 HH:mm" : "yyyy年M月d日", CultureInfo.InvariantCulture);

    /// <summary>A calendar date like "2026年12月1日".</summary>
    public static string FormatDate(DateOnly value) => value.ToString("yyyy年M月d日", CultureInfo.InvariantCulture);
}
