using Serilog;

namespace costats.Application;

public static class TaskExtensions
{
    /// <summary>
    /// Lets a task run without awaiting it, logging its exception instead of leaving it unobserved.
    /// Cancellation is not logged.
    /// </summary>
    public static void Forget(this Task task, string operation)
    {
        task.ContinueWith(
            static (t, state) => Log.Warning(t.Exception!.GetBaseException(), "Background task {Operation} failed", state),
            operation,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
