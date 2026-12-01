namespace costats.Application.Settings;

public sealed class AppSettings
{
    public int RefreshMinutes { get; set; } = 5;
    public string Hotkey { get; set; } = "Ctrl+Alt+U";
    public bool StartAtLogin { get; set; } = false;

    /// <summary>
    /// Whether multicc integration is enabled. Default true when multicc is detected.
    /// </summary>
    public bool MulticcEnabled { get; set; } = true;

    /// <summary>
    /// When set, only show this single profile instead of all profiles stacked.
    /// Null means "show all profiles" (stacked mode).
    /// </summary>
    public string? MulticcSelectedProfile { get; set; }

    /// <summary>
    /// Override path for multicc config directory. Null means auto-detect (~/.multicc or $MULTICC_DIR).
    /// </summary>
    public string? MulticcConfigPath { get; set; }

    /// <summary>
    /// Whether the GitHub Copilot personal usage provider is enabled.
    /// </summary>
    public bool CopilotEnabled { get; set; } = false;

    /// <summary>
    /// Claude quota source: "Auto" (OAuth → CLI → Web), "OAuth", "Web" or "CLI".
    /// </summary>
    public string ClaudeUsageSource { get; set; } = "Auto";

    /// <summary>
    /// Allow launching the Claude Code CLI (<c>claude /usage</c>) when OAuth is unavailable.
    /// </summary>
    public bool ClaudeCliFallbackEnabled { get; set; } = true;

    /// <summary>Show Extra usage spend, prepaid credits and cloud credits.</summary>
    public bool ClaudeShowCredits { get; set; } = true;

    /// <summary>Show saved Limit Reset Credits ("Reset for free").</summary>
    public bool ClaudeShowResetCredits { get; set; } = true;

    /// <summary>Show plan renewal / expiry dates (requires a claude.ai session cookie).</summary>
    public bool ClaudeShowSubscriptionDates { get; set; } = true;

    /// <summary>Show model-specific weekly windows (Sonnet/Opus/Fable only) and Daily Routines.</summary>
    public bool ClaudeShowModelWindows { get; set; } = true;

    /// <summary>Poll status.claude.com and show incidents.</summary>
    public bool ClaudeStatusPageEnabled { get; set; } = true;

    /// <summary>Group Admin API spend by workspace.</summary>
    public bool ClaudeWorkspaceSpendEnabled { get; set; } = false;
}
