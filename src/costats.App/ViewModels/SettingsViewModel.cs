using CommunityToolkit.Mvvm.ComponentModel;
using costats.App.Services;
using costats.Application;
using costats.Application.Pulse;
using costats.Application.Security;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Claude;
using costats.Infrastructure.Security;
using costats.Infrastructure.Settings;
using Microsoft.Win32;
using Serilog;

namespace costats.App.ViewModels;

/// <summary>A dropdown choice: the value saved in settings.json and its Chinese label.</summary>
public sealed record SettingOption<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private const string StartupRegistryKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "costats";
    private const int DefaultRefreshMinutes = 5;
    private const string SessionLabel = "claude.ai 会话";
    private const string AdminKeyLabel = "管理 API 密钥";

    private readonly JsonSettingsStore _settingsStore;
    private readonly AppSettings _settings;
    private readonly PulseOrchestrator _pulseOrchestrator;
    private readonly CredentialVault _credentialVault;
    private readonly ThemeService _theme;

    public SettingsViewModel(
        JsonSettingsStore settingsStore,
        AppSettings settings,
        PulseOrchestrator pulseOrchestrator,
        CredentialVault credentialVault,
        ThemeService theme)
    {
        _settingsStore = settingsStore;
        _settings = settings;
        _pulseOrchestrator = pulseOrchestrator;
        _credentialVault = credentialVault;
        _theme = theme;

        selectedTheme = Find(Themes, settings.Theme);
        selectedCurrency = Find(Currencies, settings.DisplayCurrency);
        exchangeRateStatus = new MoneyFormat(MoneyFormat.NormalizeCurrency(settings.DisplayCurrency), null).RateNote ?? string.Empty;
        selectedUsageSource = Find(UsageSources, settings.ClaudeUsageSource);
        selectedRefreshOption = RefreshOptions.FirstOrDefault(o => o.Value == settings.RefreshMinutes)
            ?? RefreshOptions.First(o => o.Value == DefaultRefreshMinutes);
        startAtLogin = GetStartupRegistryValue();
        widgetStaysOpen = settings.WidgetStaysOpen;
        claudeCliFallbackEnabled = settings.ClaudeCliFallbackEnabled;
        claudeShowCredits = settings.ClaudeShowCredits;
        claudeShowResetCredits = settings.ClaudeShowResetCredits;
        claudeShowSubscriptionDates = settings.ClaudeShowSubscriptionDates;
        claudeShowModelWindows = settings.ClaudeShowModelWindows;
        claudeStatusPageEnabled = settings.ClaudeStatusPageEnabled;
        claudeWorkspaceSpendEnabled = settings.ClaudeWorkspaceSpendEnabled;
        LoadClaudeSecretStatusAsync().Forget("Reading saved secrets");
        _pulseOrchestrator.Updated += OnPulseUpdated;
    }

    public static IReadOnlyList<SettingOption<string>> Themes { get; } =
    [
        new("System", "跟随系统"),
        new("Light", "浅色"),
        new("Dark", "深色")
    ];

    /// <summary>Dollar amounts are shown in yen at the ECB reference rate, which is fetched only while yen is chosen.</summary>
    public static IReadOnlyList<SettingOption<string>> Currencies { get; } =
    [
        new("USD", "美元（USD）"),
        new("JPY", "日元（JPY）")
    ];

    /// <summary>Auto tries the Claude Code login (OAuth), then <c>claude /usage</c>, then the claude.ai cookie.</summary>
    public static IReadOnlyList<SettingOption<string>> UsageSources { get; } =
    [
        new("Auto", "自动"),
        new("OAuth", ClaudeReadingBuilder.SourceLabel(ClaudeDataSource.OAuth)),
        new("CLI", ClaudeReadingBuilder.SourceLabel(ClaudeDataSource.Cli)),
        new("Web", ClaudeReadingBuilder.SourceLabel(ClaudeDataSource.Web))
    ];

    public static IReadOnlyList<SettingOption<int>> RefreshOptions { get; } =
        [.. new[] { 1, 2, 3, 5, 10, 15 }.Select(m => new SettingOption<int>(m, $"{m} 分钟"))];

    [ObservableProperty]
    private SettingOption<string> selectedTheme;

    [ObservableProperty]
    private SettingOption<string> selectedCurrency;

    /// <summary>Which exchange rate the widget uses, shown under the currency choice; empty for dollars.</summary>
    [ObservableProperty]
    private string exchangeRateStatus;

    [ObservableProperty]
    private SettingOption<string> selectedUsageSource;

    [ObservableProperty]
    private SettingOption<int> selectedRefreshOption;

    [ObservableProperty]
    private bool startAtLogin;

    [ObservableProperty]
    private bool widgetStaysOpen;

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

    partial void OnSelectedThemeChanged(SettingOption<string> value)
    {
        _settings.Theme = value.Value;
        _theme.Apply(value.Value);
        Save();
    }

    partial void OnSelectedRefreshOptionChanged(SettingOption<int> value)
    {
        _settings.RefreshMinutes = value.Value;
        _pulseOrchestrator.UpdateRefreshInterval(TimeSpan.FromMinutes(value.Value));
        Save();
    }

    partial void OnWidgetStaysOpenChanged(bool value)
    {
        _settings.WidgetStaysOpen = value;
        Save();
    }

    partial void OnStartAtLoginChanged(bool value)
    {
        _settings.StartAtLogin = value;
        SetStartupRegistryValue(value);
        Save();
    }

    partial void OnSelectedCurrencyChanged(SettingOption<string> value) => ApplyClaudeSetting(s => s.DisplayCurrency = value.Value);

    partial void OnSelectedUsageSourceChanged(SettingOption<string> value) => ApplyClaudeSetting(s => s.ClaudeUsageSource = value.Value);

    partial void OnClaudeCliFallbackEnabledChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeCliFallbackEnabled = value);

    partial void OnClaudeShowCreditsChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeShowCredits = value);

    partial void OnClaudeShowResetCreditsChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeShowResetCredits = value);

    partial void OnClaudeShowSubscriptionDatesChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeShowSubscriptionDates = value);

    partial void OnClaudeShowModelWindowsChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeShowModelWindows = value);

    partial void OnClaudeStatusPageEnabledChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeStatusPageEnabled = value);

    partial void OnClaudeWorkspaceSpendEnabledChanged(bool value) => ApplyClaudeSetting(s => s.ClaudeWorkspaceSpendEnabled = value);

    /// <summary>Saves (or clears, when empty) the claude.ai sessionKey used by the Web source.</summary>
    public async Task SaveClaudeSessionKeyAsync(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Length > 0 && ClaudeWebClient.ExtractSessionKey(trimmed) is null)
        {
            ClaudeSessionKeyStatus = "请粘贴 sessionKey 的值（sk-ant-…），或包含它的 Cookie 请求头。";
            return;
        }

        await SaveClaudeSecretAsync(CredentialKeys.ClaudeWebSessionKey, trimmed, s => ClaudeSessionKeyStatus = s, SessionLabel);
    }

    /// <summary>Saves (or clears, when empty) the Anthropic Admin API key.</summary>
    public async Task SaveClaudeAdminKeyAsync(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Length > 0 && !trimmed.StartsWith("sk-ant-admin", StringComparison.Ordinal))
        {
            ClaudeAdminKeyStatus = "管理 API 密钥应以 sk-ant-admin 开头。";
            return;
        }

        await SaveClaudeSecretAsync(CredentialKeys.ClaudeAdminKey, trimmed, s => ClaudeAdminKeyStatus = s, AdminKeyLabel);
    }

    /// <summary>
    /// Applies a Claude setting: the widget is redrawn from the last data at once, then refreshed
    /// for anything the setting has to fetch (status page, plan dates, workspaces, another source).
    /// </summary>
    private void ApplyClaudeSetting(Action<AppSettings> apply)
    {
        apply(_settings);
        Save();
        _pulseOrchestrator.Redraw();
        _pulseOrchestrator.RefreshAsync(showProgress: false).Forget("Refresh after a settings change");
    }

    /// <summary>Every reading carries the exchange rate it was shown with; the status line follows it.</summary>
    private void OnPulseUpdated(PulseState state)
    {
        if (state.Reading is { } reading)
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(
                () => ExchangeRateStatus = reading.Money.RateNote ?? string.Empty);
        }
    }

    private async Task SaveClaudeSecretAsync(string key, string value, Action<string> setStatus, string label)
    {
        try
        {
            await _credentialVault.SaveAsync(key, value, CancellationToken.None);
            setStatus(value.Length == 0 ? $"{label}已清除。" : $"{label}已保存到 Windows 凭据管理器。");
            _pulseOrchestrator.RefreshAsync(showProgress: false).Forget("Refresh after saving a secret");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Saving secret {Key} failed", key);
            setStatus($"无法保存 {label}：{ErrorText.Describe(ex)}");
        }
    }

    private async Task LoadClaudeSecretStatusAsync()
    {
        try
        {
            var session = await _credentialVault.LoadAsync(CredentialKeys.ClaudeWebSessionKey, CancellationToken.None);
            ClaudeSessionKeyStatus = string.IsNullOrWhiteSpace(session) ? $"尚未保存 {SessionLabel}。" : $"已保存 {SessionLabel}。";
            var admin = await _credentialVault.LoadAsync(CredentialKeys.ClaudeAdminKey, CancellationToken.None);
            ClaudeAdminKeyStatus = !string.IsNullOrWhiteSpace(admin) ? $"已保存{AdminKeyLabel}。"
                : string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_ADMIN_KEY")) ? $"尚未保存{AdminKeyLabel}。"
                : "正在使用环境变量 ANTHROPIC_ADMIN_KEY。";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Reading saved Claude secrets failed");
        }
    }

    private void Save() => _settingsStore.SaveAsync(_settings, CancellationToken.None).Forget("Saving settings");

    private static SettingOption<string> Find(IReadOnlyList<SettingOption<string>> options, string? value)
        => options.FirstOrDefault(o => o.Value.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? options[0];

    private static bool GetStartupRegistryValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegistryKey, false);
            return key?.GetValue(AppName) is not null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Reading the startup registry value failed");
            return false;
        }
    }

    private static void SetStartupRegistryValue(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegistryKey, true);
            if (key is null) return;

            if (!enable)
            {
                key.DeleteValue(AppName, false);
            }
            else if (Environment.ProcessPath is { Length: > 0 } exePath)
            {
                key.SetValue(AppName, $"\"{exePath}\"");
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Writing the startup registry value failed");
        }
    }
}
