using costats.Core.Pulse;
using costats.Infrastructure.Claude;
using Serilog;

namespace costats.Application.Pulse;

/// <summary>
/// Reads <see cref="ClaudeSource"/> on a timer and raises <see cref="Updated"/> with each new state.
/// Only one read runs at a time.
/// </summary>
public sealed class PulseOrchestrator : IDisposable
{
    private readonly ClaudeSource _source;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _intervalLock = new();
    private TimeSpan _interval;
    private CancellationTokenSource? _wait;
    private PulseState _state = PulseState.Empty;

    public PulseOrchestrator(ClaudeSource source, TimeSpan interval)
    {
        _source = source;
        _interval = interval;
    }

    /// <summary>Raised on a background thread after every refresh and when a visible refresh starts.</summary>
    public event Action<PulseState>? Updated;

    /// <summary>Starts the timer; the first read runs immediately with the progress indicator.</summary>
    public void Start() => _ = RunAsync();

    public void UpdateRefreshInterval(TimeSpan interval)
    {
        lock (_intervalLock)
        {
            _interval = interval;
            _wait?.Cancel();
        }
    }

    /// <summary>
    /// Reads Claude now. <paramref name="showProgress"/> publishes a refreshing state first;
    /// <paramref name="skipIfBusy"/> returns at once instead of queueing behind a read in progress.
    /// </summary>
    public async Task RefreshAsync(bool showProgress, bool skipIfBusy = false)
    {
        var token = _stop.Token;
        if (skipIfBusy)
        {
            if (!await _gate.WaitAsync(0, token).ConfigureAwait(false)) return;
        }
        else
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
        }

        try
        {
            if (showProgress)
            {
                Publish(_state with { IsRefreshing = true });
            }

            var reading = await _source.ReadAsync(token).ConfigureAwait(false);
            Publish(new PulseState(reading, DateTimeOffset.UtcNow, IsRefreshing: false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Claude refresh failed");
            // Keep the last reading on screen with the failure shown above it.
            var error = $"刷新失败：{ErrorText.Describe(ex)}";
            var reading = _state.Reading is { } last ? last with { Error = error } : new ProviderReading(null, null, error) { Error = error };
            Publish(_state with { Reading = reading, IsRefreshing = false });
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Shows the last reading again under the current display settings at once, without fetching.
    /// Callers still refresh afterwards for anything a newly enabled setting has to fetch.
    /// </summary>
    public void Redraw()
    {
        if (_source.Rebuild() is { } reading)
        {
            Publish(_state with { Reading = reading });
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_intervalLock)
        {
            _wait?.Dispose();
            _wait = null;
        }
    }

    private async Task RunAsync()
    {
        await RefreshAsync(showProgress: true).ConfigureAwait(false);

        while (!_stop.IsCancellationRequested)
        {
            TimeSpan interval;
            CancellationTokenSource wait;
            lock (_intervalLock)
            {
                _wait?.Dispose();
                _wait = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                wait = _wait;
                interval = _interval;
            }

            try
            {
                await Task.Delay(interval, wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopped, or the interval changed and the wait restarts with the new one.
                continue;
            }

            await RefreshAsync(showProgress: false).ConfigureAwait(false);
        }
    }

    private void Publish(PulseState state)
    {
        _state = state;
        Updated?.Invoke(state);
    }
}
