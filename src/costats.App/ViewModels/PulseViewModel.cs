using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using costats.Application.Pulse;
using costats.Core.Pulse;

namespace costats.App.ViewModels;

public sealed partial class PulseViewModel : ObservableObject, IObserver<PulseState>, IDisposable
{
    private const string ClaudeProviderId = "claude";

    private readonly IPulseOrchestrator _orchestrator;
    private readonly IDisposable _subscription;
    private readonly string _displayName;

    public PulseViewModel(IPulseOrchestrator orchestrator, IEnumerable<ISignalSource> sources)
    {
        _orchestrator = orchestrator;
        _displayName = sources
            .Select(source => source.Profile)
            .FirstOrDefault(profile => profile.ProviderId.Equals(ClaudeProviderId, StringComparison.OrdinalIgnoreCase))
            ?.DisplayName ?? "Claude";
        _subscription = orchestrator.PulseStream.Subscribe(this);
    }

    [ObservableProperty]
    private ProviderPulseViewModel claude = new();

    [ObservableProperty]
    private bool isRefreshing = true; // Start true to show spinner on initial load

    /// <summary>
    /// Silently refresh Claude (no loading indicator).
    /// </summary>
    public async Task RefreshSilentlyAsync()
    {
        try
        {
            await _orchestrator.RefreshProviderAsync(ClaudeProviderId, CancellationToken.None);
        }
        catch
        {
            // Silent refresh failures are non-blocking
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        // Show loading indicator immediately for responsive UX
        IsRefreshing = true;
        try
        {
            await _orchestrator.RefreshOnceAsync(RefreshTrigger.Manual, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Log but don't crash - refresh failures should not take down the app
            System.Diagnostics.Debug.WriteLine($"Refresh failed: {ex.Message}");
        }
        finally
        {
            // Ensure loading indicator is hidden even if orchestrator doesn't publish
            IsRefreshing = false;
        }
    }

    public void OnNext(PulseState value)
    {
        // Use BeginInvoke (async) instead of Invoke to avoid blocking the UI thread
        // This allows window deactivation to work even during data updates
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            IsRefreshing = value.IsRefreshing;

            // Keep the last state while a refresh is in flight
            if (value.Providers.TryGetValue(ClaudeProviderId, out var reading))
            {
                Claude = ProviderPulseViewModel.FromReading(reading, ClaudeProviderId, _displayName);
            }
        });
    }

    public void OnError(Exception error)
    {
    }

    public void OnCompleted()
    {
    }

    public void Dispose()
    {
        _subscription.Dispose();
    }
}
