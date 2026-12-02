using System.IO.Pipes;
using System.Security.Principal;
using Serilog;

namespace costats.App.Services;

/// <summary>
/// Keeps one costats per user: the first instance owns a named mutex and listens on a named pipe;
/// a later instance sends it an <see cref="ActivationMessage"/> instead of starting.
/// </summary>
public sealed class SingleInstanceCoordinator : IDisposable
{
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _stop = new();
    private Task? _listener;

    public SingleInstanceCoordinator(string appId)
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? "default";
        PipeName = $"{appId}.pipe.{sid}";
        _mutex = new Mutex(initiallyOwned: true, $"Global\\{appId}.mutex.{sid}", out var createdNew);
        IsPrimary = createdNew;
    }

    public bool IsPrimary { get; }

    public string PipeName { get; }

    /// <summary>Starts listening in the background for activation messages from later instances (primary only).</summary>
    public void StartListener(Func<ActivationMessage, Task> onActivation)
    {
        if (IsPrimary && _listener is null)
        {
            _listener = Task.Run(() => ListenAsync(onActivation, _stop.Token));
        }
    }

    public static async Task SignalPrimaryAsync(string pipeName, ActivationMessage message, TimeSpan timeout)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous);

        await client.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
        await using var writer = new StreamWriter(client) { AutoFlush = true };
        await writer.WriteLineAsync(message.ToString()).WaitAsync(timeoutCts.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _listener?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // The listener logs its own failures.
        }

        if (IsPrimary)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Released already, or by another thread.
            }
        }

        _mutex.Dispose();
        _stop.Dispose();
    }

    private async Task ListenAsync(Func<ActivationMessage, Task> onActivation, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Message,
                    PipeOptions.Asynchronous);

                try
                {
                    await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                    using var reader = new StreamReader(server);
                    var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (Enum.TryParse(line, ignoreCase: true, out ActivationMessage message))
                    {
                        await onActivation(message).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Named pipe listener error");
                }
            }
        }
        catch (Exception ex)
        {
            // Creating the pipe failed; later instances then just exit without showing the widget.
            Log.Error(ex, "Named pipe listener stopped");
        }
    }
}
