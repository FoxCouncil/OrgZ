// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Helpers;

/// <summary>
/// Starts a task nobody awaits and OBSERVES its failure. A bare <c>_ = SomethingAsync()</c>
/// discards the fault entirely: at best it's an unobserved-task exception nobody sees, at
/// worst it's half-finished sidebar or device state with no trace of why. Promoted out of
/// MainWindowViewModel so every fire-and-forget in the app can use it.
/// </summary>
public static class TaskObserver
{
    private static readonly Serilog.ILogger _log = Services.Logging.For("FireAndForget");

    public static void FireAndForget(Task task, string what)
    {
        _ = task.ContinueWith(
            t => _log.Error(t.Exception, "{What} failed", what),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Runs the body of an event handler that awaits.
    ///
    /// An event handler cannot hand its task to anyone, so the usual shape is
    /// <c>async void</c>, and an exception that leaves an <c>async void</c> method goes
    /// straight to the dispatcher (or, off the UI thread, to the runtime) and ends the app:
    /// one failed clipboard write or service call closes the player. Run from here, a
    /// failure is logged and the app goes on. The body starts at once on the caller's
    /// thread and runs to its first await there, as it did inside the handler.
    /// </summary>
    public static void Run(Func<Task> body, string what)
    {
        Task task;
        try
        {
            task = body();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "{What} failed", what);
            return;
        }

        FireAndForget(task, what);
    }
}
