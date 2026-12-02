using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using costats.Application.Pulse;
using costats.Core.Pulse;
using costats.Infrastructure.Claude;

namespace costats.App.ViewModels;

public sealed partial class PulseViewModel : ObservableObject, IDisposable
{
    private readonly PulseOrchestrator _orchestrator;

    public PulseViewModel(PulseOrchestrator orchestrator)
    {
        _orchestrator = orchestrator;
        _orchestrator.Updated += OnUpdated;
    }

    [ObservableProperty]
    private ProviderPulseViewModel claude = new();

    [ObservableProperty]
    private bool isRefreshing = true; // Spinner until the first read finishes

    /// <summary>Refreshes without the progress indicator; does nothing while a read is running.</summary>
    public Task RefreshSilentlyAsync() => _orchestrator.RefreshAsync(showProgress: false, skipIfBusy: true);

    [RelayCommand]
    private Task RefreshAsync() => _orchestrator.RefreshAsync(showProgress: true);

    private void OnUpdated(PulseState state)
    {
        // BeginInvoke, not Invoke: a blocked UI thread would otherwise stall the refresh loop.
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            IsRefreshing = state.IsRefreshing;
            if (state.Reading is { } reading)
            {
                Claude = ProviderPulseViewModel.FromReading(reading, ClaudeSource.ProviderId, ClaudeSource.DisplayName);
            }
        });
    }

    public void Dispose() => _orchestrator.Updated -= OnUpdated;
}
