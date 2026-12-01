using System.Diagnostics;
using System.Reflection;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using costats.App.Services.Updates;
using costats.Application.Pulse;
using costats.Application.Security;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Providers;
using Microsoft.Win32;
using System.Linq;

namespace costats.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsStore _settingsStore;
    private readonly AppSettings _settings;
    private readonly IPulseOrchestrator _pulseOrchestrator;
    private readonly ICredentialVault _credentialVault;
    private readonly CopilotUsageFetcher _copilotFetcher;
    private readonly StartupUpdateCoordinator? _updateCoordinator;
    private readonly IMulticcDiscovery? _multiccDiscovery;
    private const string StartupRegistryKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "costats";

    public SettingsViewModel(
        ISettingsStore settingsStore,
        AppSettings settings,
        IPulseOrchestrator pulseOrchestrator,
        ICredentialVault credentialVault,
        CopilotUsageFetcher copilotFetcher,
        StartupUpdateCoordinator? updateCoordinator = null,
        IMulticcDiscovery? multiccDiscovery = null)
    {
        _settingsStore = settingsStore;
        _settings = settings;
        _pulseOrchestrator = pulseOrchestrator;
        _credentialVault = credentialVault;
        _copilotFetcher = copilotFetcher;
        _updateCoordinator = updateCoordinator;
        _multiccDiscovery = multiccDiscovery;

        refreshMinutes = settings.RefreshMinutes;
        startAtLogin = GetStartupRegistryValue();

        multiccDetected = _multiccDiscovery?.IsDetected ?? false;
        multiccEnabled = settings.MulticcEnabled;
        multiccSelectedProfile = settings.MulticcSelectedProfile;
        multiccProfileNames = _multiccDiscovery?.Profiles.Select(p => p.Name).ToList() ?? [];
        multiccProfileCount = multiccProfileNames.Count;

        copilotEnabled = settings.CopilotEnabled;
        _ = LoadCopilotTokenStatusAsync();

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

    [ObservableProperty]
    private bool isCheckingForUpdates;

    [ObservableProperty]
    private string updateStatusText = string.Empty;

    [ObservableProperty]
    private bool multiccDetected;

    [ObservableProperty]
    private bool multiccEnabled;

    [ObservableProperty]
    private string? multiccSelectedProfile;

    [ObservableProperty]
    private IReadOnlyList<string> multiccProfileNames = [];

    [ObservableProperty]
    private int multiccProfileCount;

    [ObservableProperty]
    private string multiccRestartMessage = string.Empty;

    [ObservableProperty]
    private bool copilotEnabled;

    [ObservableProperty]
    private bool hasCopilotToken;

    [ObservableProperty]
    private string copilotTokenStatus = string.Empty;

    [ObservableProperty]
    private bool isCopilotTokenBusy;

    public bool IsMulticcAllProfiles => MulticcSelectedProfile is null;

    public string Version { get; } =
        (Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion ?? "unknown")
        .Split('+')[0];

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

    partial void OnMulticcEnabledChanged(bool value)
    {
        _settings.MulticcEnabled = value;
        MulticcRestartMessage = "Restart required to apply changes.";
        _ = SaveSettingsAsync();
    }

    partial void OnMulticcSelectedProfileChanged(string? value)
    {
        _settings.MulticcSelectedProfile = value;
        MulticcRestartMessage = "Restart required to apply changes.";
        OnPropertyChanged(nameof(IsMulticcAllProfiles));
        _ = SaveSettingsAsync();
    }

    partial void OnCopilotEnabledChanged(bool value)
    {
        _settings.CopilotEnabled = value;
        _ = SaveSettingsAsync();
        _ = _pulseOrchestrator.RefreshOnceAsync(RefreshTrigger.Silent, CancellationToken.None);
    }

    public async Task SaveCopilotTokenAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            CopilotTokenStatus = "Copilot token is required.";
            return;
        }

        IsCopilotTokenBusy = true;
        try
        {
            var trimmedToken = token.Trim();
            await _credentialVault.SaveAsync(CredentialKeys.CopilotToken, trimmedToken, CancellationToken.None);
            var validation = await _copilotFetcher.FetchAsync(trimmedToken, CancellationToken.None);
            HasCopilotToken = true;
            CopilotTokenStatus = validation.Status == CopilotFetchStatus.Success
                ? "Copilot token saved."
                : validation.StatusSummary;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Copilot token save failed: {ex.Message}");
            CopilotTokenStatus = "Could not save Copilot token.";
        }
        finally
        {
            IsCopilotTokenBusy = false;
        }
    }

    [RelayCommand]
    private async Task ClearCopilotTokenAsync()
    {
        IsCopilotTokenBusy = true;
        try
        {
            await _credentialVault.SaveAsync(CredentialKeys.CopilotToken, string.Empty, CancellationToken.None);
            HasCopilotToken = false;
            CopilotTokenStatus = "Copilot token cleared.";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Copilot token clear failed: {ex.Message}");
            CopilotTokenStatus = "Could not clear Copilot token.";
        }
        finally
        {
            IsCopilotTokenBusy = false;
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (_updateCoordinator is null)
        {
            UpdateStatusText = "Updates are not available.";
            return;
        }

        // Cancel any previous in-flight check before starting a new one
        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _updateCheckCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = _updateCheckCts.Token;

        IsCheckingForUpdates = true;
        UpdateStatusText = "Checking for updates...";

        try
        {
            var result = await Task.Run(() => _updateCoordinator.CheckAndStageUpdateAsync(ct, forceCheck: true), ct);

            switch (result)
            {
                case UpdateCheckResult.UpdateStaged:
                case UpdateCheckResult.UpdateAlreadyStaged:
                    UpdateStatusText = "Update found. Restarting...";
                    if (await Task.Run(() => _updateCoordinator.TryApplyPendingUpdateAsync(ct, manualTrigger: true), ct))
                    {
                        // Use BeginInvoke to avoid any potential deadlock with synchronous Invoke
                        _ = System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                            System.Windows.Application.Current.Shutdown(0));
                    }
                    else
                    {
                        UpdateStatusText = "Update staged. Restart to apply.";
                        IsCheckingForUpdates = false;
                    }
                    break;

                case UpdateCheckResult.UpToDate:
                case UpdateCheckResult.Skipped:
                    UpdateStatusText = "You're up to date.";
                    IsCheckingForUpdates = false;
                    break;

                case UpdateCheckResult.Disabled:
                    UpdateStatusText = "Updates are not available.";
                    IsCheckingForUpdates = false;
                    break;

                case UpdateCheckResult.AlreadyRunning:
                    UpdateStatusText = "Update check already in progress.";
                    IsCheckingForUpdates = false;
                    break;

                case UpdateCheckResult.CheckFailed:
                default:
                    UpdateStatusText = "Could not check for updates.";
                    IsCheckingForUpdates = false;
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText = "Update check timed out. Try again.";
            IsCheckingForUpdates = false;
        }
        catch
        {
            UpdateStatusText = "Could not check for updates.";
            IsCheckingForUpdates = false;
        }
    }

    private CancellationTokenSource? _updateCheckCts;

    private async Task LoadCopilotTokenStatusAsync()
    {
        try
        {
            var token = await _credentialVault.LoadAsync(CredentialKeys.CopilotToken, CancellationToken.None);
            HasCopilotToken = !string.IsNullOrWhiteSpace(token);
            CopilotTokenStatus = HasCopilotToken ? string.Empty : "Copilot token not set.";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Copilot token load failed: {ex.Message}");
            CopilotTokenStatus = "Could not load Copilot token.";
        }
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
