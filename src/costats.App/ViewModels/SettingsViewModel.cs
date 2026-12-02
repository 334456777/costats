using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using costats.App.Services;
using costats.Application.Pulse;
using costats.Application.Security;
using costats.Application.Settings;
using costats.Core.Pulse;
using Microsoft.Win32;

namespace costats.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsStore _settingsStore;
    private readonly AppSettings _settings;
    private readonly IPulseOrchestrator _pulseOrchestrator;
    private readonly ICredentialVault _credentialVault;
    private readonly ThemeService _theme;
    private const string StartupRegistryKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "costats";

    public SettingsViewModel(
        ISettingsStore settingsStore,
        AppSettings settings,
        IPulseOrchestrator pulseOrchestrator,
        ICredentialVault credentialVault,
        ThemeService theme)
    {
        _settingsStore = settingsStore;
        _settings = settings;
        _pulseOrchestrator = pulseOrchestrator;
        _credentialVault = credentialVault;
        _theme = theme;

        selectedTheme = Themes.FirstOrDefault(t => t.Equals(settings.Theme, StringComparison.OrdinalIgnoreCase)) ?? "System";
        refreshMinutes = settings.RefreshMinutes;
        startAtLogin = GetStartupRegistryValue();

        claudeUsageSource = ClaudeUsageSources.FirstOrDefault(s => s.Equals(settings.ClaudeUsageSource, StringComparison.OrdinalIgnoreCase)) ?? "Auto";
        claudeCliFallbackEnabled = settings.ClaudeCliFallbackEnabled;
        claudeShowCredits = settings.ClaudeShowCredits;
        claudeShowResetCredits = settings.ClaudeShowResetCredits;
        claudeShowSubscriptionDates = settings.ClaudeShowSubscriptionDates;
        claudeShowModelWindows = settings.ClaudeShowModelWindows;
        claudeStatusPageEnabled = settings.ClaudeStatusPageEnabled;
        claudeWorkspaceSpendEnabled = settings.ClaudeWorkspaceSpendEnabled;
        _ = LoadClaudeSecretStatusAsync();
    }

    public static IReadOnlyList<string> ClaudeUsageSources { get; } = ["Auto", "OAuth", "CLI", "Web"];

    public static IReadOnlyList<string> Themes => ThemeService.Choices;

    [ObservableProperty]
    private string selectedTheme;

    partial void OnSelectedThemeChanged(string value)
    {
        _settings.Theme = value;
        _theme.Apply(value);
        _ = SaveSettingsAsync();
    }

    [ObservableProperty]
    private string claudeUsageSource;

    [ObservableProperty]
    private bool claudeCliFallbackEnabled;

    [ObservableProperty]
    private bool claudeShowCredits;

    [ObservableProperty]
    private bool claudeShowResetCredits;

    [ObservableProperty]
    private bool claudeShowSubscriptionDates;

    [ObservableProperty]
    private bool claudeShowModelWindows;

    [ObservableProperty]
    private bool claudeStatusPageEnabled;

    [ObservableProperty]
    private bool claudeWorkspaceSpendEnabled;

    [ObservableProperty]
    private string claudeSessionKeyStatus = string.Empty;

    [ObservableProperty]
    private string claudeAdminKeyStatus = string.Empty;

    partial void OnClaudeUsageSourceChanged(string value) => ApplyClaudeSetting(s => s.ClaudeUsageSource = value);

    partial void OnClaudeCliFallbackEnabledChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeCliFallbackEnabled = value);

    partial void OnClaudeShowCreditsChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeShowCredits = value);

    partial void OnClaudeShowResetCreditsChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeShowResetCredits = value);

    partial void OnClaudeShowSubscriptionDatesChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeShowSubscriptionDates = value);

    partial void OnClaudeShowModelWindowsChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeShowModelWindows = value);

    partial void OnClaudeStatusPageEnabledChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeStatusPageEnabled = value);

    partial void OnClaudeWorkspaceSpendEnabledChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeWorkspaceSpendEnabled = value);

    private void ApplyClaudeSetting(Action<AppSettings> apply)
    {
        apply(_settings);
        _ = SaveSettingsAsync();
        _ = _pulseOrchestrator.RefreshOnceAsync(RefreshTrigger.Silent, CancellationToken.None);
    }

    /// <summary>Saves (or clears, when empty) the claude.ai sessionKey used by the Web source.</summary>
    public async Task SaveClaudeSessionKeyAsync(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Length > 0 && Infrastructure.Claude.ClaudeWebClient.ExtractSessionKey(trimmed) is null)
        {
            ClaudeSessionKeyStatus = "Paste the sessionKey value (sk-ant-…) or a Cookie header that contains it.";
            return;
        }

        await SaveClaudeSecretAsync(CredentialKeys.ClaudeWebSessionKey, trimmed, s => ClaudeSessionKeyStatus = s, "claude.ai session");
    }

    /// <summary>Saves (or clears, when empty) the Anthropic Admin API key.</summary>
    public async Task SaveClaudeAdminKeyAsync(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Length > 0 && !trimmed.StartsWith("sk-ant-admin", StringComparison.Ordinal))
        {
            ClaudeAdminKeyStatus = "Admin API keys start with sk-ant-admin.";
            return;
        }

        await SaveClaudeSecretAsync(CredentialKeys.ClaudeAdminKey, trimmed, s => ClaudeAdminKeyStatus = s, "Admin API key");
    }

    private async Task SaveClaudeSecretAsync(string key, string value, Action<string> setStatus, string label)
    {
        try
        {
            await _credentialVault.SaveAsync(key, value, CancellationToken.None);
            setStatus(value.Length == 0 ? $"{label} cleared." : $"{label} saved to Windows Credential Manager.");
            _ = _pulseOrchestrator.RefreshOnceAsync(RefreshTrigger.Silent, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Claude secret save failed: {ex.Message}");
            setStatus($"Could not save {label}.");
        }
    }

    private async Task LoadClaudeSecretStatusAsync()
    {
        try
        {
            var session = await _credentialVault.LoadAsync(CredentialKeys.ClaudeWebSessionKey, CancellationToken.None);
            ClaudeSessionKeyStatus = string.IsNullOrWhiteSpace(session) ? "No claude.ai session saved." : "claude.ai session saved.";
            var admin = await _credentialVault.LoadAsync(CredentialKeys.ClaudeAdminKey, CancellationToken.None);
            ClaudeAdminKeyStatus = string.IsNullOrWhiteSpace(admin)
                ? (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_ADMIN_KEY")) ? "No Admin API key saved." : "Using ANTHROPIC_ADMIN_KEY.")
                : "Admin API key saved.";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Claude secret status failed: {ex.Message}");
        }
    }

    [ObservableProperty]
    private int refreshMinutes;

    [ObservableProperty]
    private bool startAtLogin;

    public static IReadOnlyList<RefreshOption> RefreshOptions { get; } = new[]
    {
        new RefreshOption(1, "1 minute"),
        new RefreshOption(2, "2 minutes"),
        new RefreshOption(3, "3 minutes"),
        new RefreshOption(5, "5 minutes"),
        new RefreshOption(10, "10 minutes"),
        new RefreshOption(15, "15 minutes"),
    };

    public RefreshOption SelectedRefreshOption
    {
        get => RefreshOptions.FirstOrDefault(o => o.Minutes == RefreshMinutes) ?? RefreshOptions[3];
        set
        {
            if (value is not null && RefreshMinutes != value.Minutes)
            {
                RefreshMinutes = value.Minutes;
                OnPropertyChanged();
            }
        }
    }

    partial void OnRefreshMinutesChanged(int value)
    {
        _settings.RefreshMinutes = value;
        _pulseOrchestrator.UpdateRefreshInterval(TimeSpan.FromMinutes(value));
        _ = SaveSettingsAsync();
        OnPropertyChanged(nameof(SelectedRefreshOption));
    }

    partial void OnStartAtLoginChanged(bool value)
    {
        _settings.StartAtLogin = value;
        SetStartupRegistryValue(value);
        _ = SaveSettingsAsync();
    }

    private async Task SaveSettingsAsync()
    {
        await _settingsStore.SaveAsync(_settings, CancellationToken.None);
    }

    private static bool GetStartupRegistryValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegistryKey, false);
            return key?.GetValue(AppName) is not null;
        }
        catch
        {
            return false;
        }
    }

    private static void SetStartupRegistryValue(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegistryKey, true);
            if (key is null) return;

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                {
                    key.SetValue(AppName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(AppName, false);
            }
        }
        catch
        {
            // Silently ignore registry errors
        }
    }
}

public sealed record RefreshOption(int Minutes, string Label)
{
    public override string ToString() => Label;
}
