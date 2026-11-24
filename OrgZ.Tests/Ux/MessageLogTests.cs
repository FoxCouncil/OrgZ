// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OrgZ.Services;
using OrgZ.ViewModels;
using OrgZ.Views;
using Serilog;

namespace OrgZ.Tests.Ux;

/// <summary>
/// A warning or an error that the app logs shows as a count in the status bar, and the count
/// opens the list. Each test logs through a real Serilog logger set up the way the app sets
/// its own up, and reads the badge and the window of the real main window.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class MessageLogTests : IDisposable
{
    private readonly UxSession _session = new();
    private readonly Serilog.Core.Logger _log;

    public MessageLogTests()
    {
        MessageLogSink.Instance.Clear();

        // Every level passes the logger itself, so what reaches the window is the app's own rule.
        _log = Logging.AddMessageLog(new LoggerConfiguration().MinimumLevel.Verbose()).CreateLogger();
    }

    public void Dispose()
    {
        _log.Dispose();
        MessageLogSink.Instance.Clear();
        _session.Dispose();
    }

    private static Button Badge(Window window)
        => window.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is StatusBarViewModel);

    /// <summary>The number on the badge, or null when the badge is not shown.</summary>
    private static string? BadgeCount(Window window)
    {
        var badge = Badge(window);
        return badge.IsEffectivelyVisible ? badge.GetVisualDescendants().OfType<TextBlock>().First().Text : null;
    }

    private static void WaitUntil(Func<bool> done, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "Timed out waiting for " + what);
            UxSession.Settle();
        }

        UxSession.Settle();
    }

    private static MessageLogDialog OpenLog(Window window)
    {
        MessageLogDialog? dialog = null;
        using (Window.WindowOpenedEvent.AddClassHandler<MessageLogDialog>((opened, _) => dialog = opened))
        {
            Badge(window).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitUntil(() => dialog is not null, "the message log");
        }

        return dialog!;
    }

    /// <summary>The lines of the log window, without the time each starts with.</summary>
    private static List<string> Lines(MessageLogDialog dialog)
        => dialog.GetVisualDescendants().OfType<ListBox>().First().Items.OfType<string>().Select(line => line[(line.IndexOf("  ", StringComparison.Ordinal) + 2)..]).ToList();

    private static void Click(Window dialog, string label)
    {
        dialog.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UxSession.Settle();
    }

    [Fact]
    public async Task A_warning_and_an_error_show_as_a_count_that_opens_the_list()
    {
        var shown = await _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
        {
            var before = BadgeCount(window);

            _log.Information("Scan finished: {Count} tracks", 12);
            _log.ForContext<MainWindowViewModel>().Warning("The device {Name} answered late", "RBX");
            _log.Error(new IOException("The disk is full."), "Copy of {Title} failed", "Downhill");
            WaitUntil(() => BadgeCount(window) == "2", "the badge to count two");

            var dialog = OpenLog(window);
            var lines = Lines(dialog);
            var title = dialog.Title;

            Click(dialog, "Clear");
            var afterClear = Lines(dialog);
            Click(dialog, "Close");
            WaitUntil(() => !dialog.IsVisible, "the message log to close");

            return (Before: before, Title: title, Lines: lines, AfterClear: afterClear, BadgeAfter: BadgeCount(window));
        });

        Assert.Null(shown.Before);
        Assert.Equal("Errors", shown.Title);
        Assert.Equal(["Warning  MainWindowViewModel: The device RBX answered late", "Error  Copy of Downhill failed (IOException: The disk is full.)"], shown.Lines);
        Assert.Empty(shown.AfterClear);
        Assert.Null(shown.BadgeAfter);
    }

    [Fact]
    public async Task A_warning_from_a_background_thread_reaches_the_badge()
    {
        var count = await _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
        {
            var logged = Task.Run(() => _log.Warning("The share stopped answering"));
            WaitUntil(() => logged.IsCompleted && BadgeCount(window) == "1", "the badge to count one");
            return BadgeCount(window);
        });

        Assert.Equal("1", count);
    }

    [Fact]
    public async Task What_was_logged_before_the_window_opened_is_in_the_list()
    {
        _log.Warning("The settings file was damaged and was reset");

        var shown = await _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
        {
            var badge = BadgeCount(window);
            var dialog = OpenLog(window);
            var lines = Lines(dialog);
            Click(dialog, "Close");
            return (Badge: badge, Lines: lines);
        });

        Assert.Equal("1", shown.Badge);
        Assert.Equal(["Warning  The settings file was damaged and was reset"], shown.Lines);
    }

    [Fact]
    public async Task The_list_keeps_the_newest_lines_when_there_are_too_many()
    {
        const int logged = MessageLogSink.Limit + 40;

        var shown = await _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
        {
            for (var n = 1; n <= logged; n++)
            {
                _log.Warning("Retry {Number}", n);
            }

            WaitUntil(() => ((MainWindow)window).ViewModel.Messages.LastOrDefault()?.EndsWith("Retry " + logged, StringComparison.Ordinal) == true, "the last line");

            var dialog = OpenLog(window);
            var lines = Lines(dialog);
            Click(dialog, "Close");
            return (Badge: BadgeCount(window), First: lines[0], Last: lines[^1], Count: lines.Count);
        });

        Assert.Equal(MessageLogSink.Limit, shown.Count);
        Assert.Equal(MessageLogSink.Limit.ToString(), shown.Badge);
        Assert.Equal("Warning  Retry 41", shown.First);
        Assert.Equal("Warning  Retry " + logged, shown.Last);
    }

    /// <summary>Opens the log window and closes it. Not inlined, so the caller's frame holds no reference to it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenAndClose(Window window)
    {
        var dialog = OpenLog(window);
        Click(dialog, "Close");
        WaitUntil(() => !dialog.IsVisible, "the message log to close");
        return new WeakReference(dialog);
    }

    [Fact]
    public async Task A_closed_log_window_leaves_memory_while_the_main_window_lives()
    {
        var alive = await _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
        {
            _log.Warning("One warning, so the badge shows");
            WaitUntil(() => BadgeCount(window) == "1", "the badge");

            // The window shown last is still held by the windowing layer until the next one is
            // shown (measured: of five, only the fifth stays). The ones before it must be gone.
            var closed = Enumerable.Range(0, 5).Select(_ => OpenAndClose(window)).ToList();
            var earlier = closed.Take(closed.Count - 1).ToList();
            for (var pass = 0; pass < 10 && earlier.Any(c => c.IsAlive); pass++)
            {
                UxSession.Settle();
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            return earlier.Count(c => c.IsAlive);
        });

        Assert.Equal(0, alive);
    }
}
