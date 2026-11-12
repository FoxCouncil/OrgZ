// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using OrgZ.Helpers;

namespace OrgZ.Tests;

/// <summary>
/// An event handler that awaits cannot hand its task to anyone. Written as <c>async void</c>,
/// an exception that leaves it goes to the dispatcher and ends the app. The app's handlers
/// run their bodies through <see cref="TaskObserver.Run"/>, which logs the failure. These
/// tests use the real dispatcher.
/// </summary>
public class AsyncHandlerTests
{
    private sealed record Outcome(bool StartedAtOnce, int ReachedTheDispatcher, bool LaterWorkRan);

    /// <summary>
    /// Runs <paramref name="handler"/> on the UI thread as an event would, lets the
    /// dispatcher work, and counts the exceptions that reached it.
    /// </summary>
    private static Task<Outcome> RaiseAsync(Action<Action> handler) => HeadlessUi.RunAsync(() =>
    {
        var reached = 0;
        void Note(object? sender, DispatcherUnhandledExceptionEventArgs e)
        {
            reached++;
            e.Handled = true;
        }

        Dispatcher.UIThread.UnhandledException += Note;
        try
        {
            var started = false;
            handler(() => started = true);
            var startedAtOnce = started;

            // What the app does next, after the handler failed.
            var later = false;
            Dispatcher.UIThread.Post(() => later = true, DispatcherPriority.Background);

            for (var pass = 0; pass < 20; pass++)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }

            return new Outcome(startedAtOnce, reached, later);
        }
        finally
        {
            Dispatcher.UIThread.UnhandledException -= Note;
        }
    });

    private static async void BareHandler(Action started)
    {
        started();
        await Task.Yield();
        throw new InvalidOperationException("the handler failed");
    }

    /// <summary>The shape the app had. This is the failure the other tests show is gone.</summary>
    [Fact]
    public async Task A_bare_async_void_handler_that_fails_reaches_the_dispatcher()
    {
        var outcome = await RaiseAsync(BareHandler);

        Assert.True(outcome.StartedAtOnce);
        Assert.Equal(1, outcome.ReachedTheDispatcher);
    }

    [Fact]
    public async Task A_handler_that_fails_after_a_wait_does_not_reach_the_dispatcher()
    {
        var outcome = await RaiseAsync(started => TaskObserver.Run(async () =>
        {
            started();
            await Task.Yield();
            throw new InvalidOperationException("the handler failed");
        }, "test handler"));

        Assert.True(outcome.StartedAtOnce, "The handler's body did not start on the caller's thread");
        Assert.Equal(0, outcome.ReachedTheDispatcher);
        Assert.True(outcome.LaterWorkRan, "The dispatcher did no more work after the handler failed");
    }

    [Fact]
    public async Task A_handler_that_fails_before_any_wait_does_not_reach_its_caller()
    {
        var outcome = await RaiseAsync(started => TaskObserver.Run(() =>
        {
            started();
            throw new InvalidOperationException("the handler failed at once");
        }, "test handler"));

        Assert.True(outcome.StartedAtOnce);
        Assert.Equal(0, outcome.ReachedTheDispatcher);
        Assert.True(outcome.LaterWorkRan);
    }

    /// <summary>Starts a task that fails and keeps no reference to it. Not inlined, so the caller's frame holds none either.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartAndDrop(string message, bool watched)
    {
        var task = Task.Run(() => throw new InvalidOperationException(message));
        if (watched)
        {
            TaskObserver.FireAndForget(task, "test work");
        }

        try
        {
            ((IAsyncResult)task).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(10));
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>How many times the runtime reported <paramref name="message"/> as a failure nobody took, after a collection.</summary>
    private static int LeftForTheCollector(string message, bool watched)
    {
        var reported = 0;
        void Note(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.InnerExceptions.Any(inner => inner.Message == message))
            {
                Interlocked.Increment(ref reported);
                e.SetObserved();
            }
        }

        TaskScheduler.UnobservedTaskException += Note;
        try
        {
            StartAndDrop(message, watched);
            for (var pass = 0; pass < 5; pass++)
            {
                Thread.Sleep(50);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            return reported;
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Note;
        }
    }

    /// <summary>
    /// Background work started with <c>_ = Work()</c> fails without a word until the collector
    /// happens to find the task, which can be minutes later. Started through
    /// <see cref="TaskObserver.FireAndForget"/>, the failure is taken when it happens.
    /// </summary>
    [Fact]
    public void A_failure_of_watched_background_work_is_taken_when_it_happens()
    {
        Assert.Equal(1, LeftForTheCollector("unwatched work failed " + Guid.NewGuid(), watched: false));
        Assert.Equal(0, LeftForTheCollector("watched work failed " + Guid.NewGuid(), watched: true));
    }

    /// <summary>
    /// Every method of the app, the compiler-made ones for lambdas included. An awaiting
    /// handler added later as <c>async void</c> fails here, by name.
    /// </summary>
    [Fact]
    public void No_method_of_the_app_is_async_void()
    {
        Type[] types;
        try
        {
            types = typeof(App).Assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = [.. ex.Types.OfType<Type>()];
        }

        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var asyncVoid = types
            .SelectMany(type => type.GetMethods(all))
            .Where(method => method.ReturnType == typeof(void) && method.GetCustomAttribute<AsyncStateMachineAttribute>() is not null)
            .Select(method => $"{method.DeclaringType!.FullName}.{method.Name}")
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(asyncVoid.Count == 0, $"{asyncVoid.Count} async void methods:\n{string.Join("\n", asyncVoid)}");
    }
}
