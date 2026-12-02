namespace costats.Application.Settings;

/// <summary>
/// User settings, saved as <c>settings.json</c>. One shared instance: the settings window changes it live
/// and <c>ClaudeSource</c> reads it again on every refresh.
/// </summary>
public sealed class AppSettings
{
    public int RefreshMinutes { get; set; } = 5;

    public string Hotkey { get; set; } = "Ctrl+Alt+U";

    public bool StartAtLogin { get; set; }

    /// <summary>Keep the widget open when it loses focus; it then closes from the tray icon or the hotkey.</summary>
    public bool WidgetStaysOpen { get; set; }

    /// <summary>Color theme: "System" (follows Windows), "Light" or "Dark".</summary>
    public string Theme { get; set; } = "System";

    /// <summary>
    /// Currency money is shown in: "USD", or "JPY" (dollar amounts converted at the ECB reference rate,
    /// fetched only while this is chosen).
    /// </summary>
    public string DisplayCurrency { get; set; } = "USD";

    /// <summary>Claude quota source: "Auto" (OAuth → CLI → Web), "OAuth", "Web" or "CLI".</summary>
    public string ClaudeUsageSource { get; set; } = "Auto";

    /// <summary>Allow launching the Claude Code CLI (<c>claude /usage</c>) when OAuth is unavailable.</summary>
    public bool ClaudeCliFallbackEnabled { get; set; } = true;

    /// <summary>Show Extra usage spend, prepaid credits and cloud credits.</summary>
    public bool ClaudeShowCredits { get; set; } = true;

    /// <summary>Show saved Limit Reset Credits ("Reset for free").</summary>
    public bool ClaudeShowResetCredits { get; set; } = true;

    /// <summary>Show plan renewal / expiry dates, only while the quota comes from claude.ai (the Web source).</summary>
    public bool ClaudeShowSubscriptionDates { get; set; } = true;

    /// <summary>Show model-specific weekly windows (Sonnet/Opus/Fable only) and Daily Routines.</summary>
    public bool ClaudeShowModelWindows { get; set; } = true;

    /// <summary>Poll status.claude.com and show incidents.</summary>
    public bool ClaudeStatusPageEnabled { get; set; } = true;

    /// <summary>Group Admin API spend by workspace.</summary>
    public bool ClaudeWorkspaceSpendEnabled { get; set; }
}
