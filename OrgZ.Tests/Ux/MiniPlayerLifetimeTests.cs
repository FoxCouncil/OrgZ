// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using OrgZ.ViewModels;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// A mini-player that is closed is gone. The app builds a new one for each switch, so one
/// that stays in memory after it closes adds up over a session, and its display would go on
/// reacting to the player. Each test opens the mini-player from the real main window the way
/// the menu command does, closes it, and then asks the runtime whether the window still exists.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class MiniPlayerLifetimeTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    private static MainWindow MainWindowWithLibrary()
    {
        var window = new MainWindow(screenshotMode: true);
        window.ViewModel.SetItems(UxSession.SampleLibrary());
        return window;
    }

    /// <summary>
    /// Opens the mini-player, lets it draw, closes it, and returns a reference that does not
    /// keep it alive. Not inlined: a reference left in the caller's frame would keep the window.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenAndClose(MainWindow main, Action<MainWindowViewModel>? whileOpen = null)
    {
        MiniPlayerWindow? opened = null;
        using (Window.WindowOpenedEvent.AddClassHandler<MiniPlayerWindow>((window, _) => opened = window))
        {
            main.ViewModel.ToggleMiniPlayer();
            UxSession.Settle();
        }

        Assert.True(opened is not null, "The command did not open a mini-player");
        Assert.True(opened!.IsVisible, "The mini-player is not on screen");

        whileOpen?.Invoke(main.ViewModel);
        UxSession.Settle();

        opened.Close();
        UxSession.Settle();

        var reference = new WeakReference(opened);
        opened = null;
        return reference;
    }

    private static async Task<int> StillAliveAsync(List<WeakReference> windows)
    {
        for (var attempt = 0; attempt < 10 && windows.Any(w => w.IsAlive); attempt++)
        {
            // The UI thread first: work it still holds for a closed window is done and dropped.
            await HeadlessUi.RunAsync(UxSession.Settle);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        return windows.Count(w => w.IsAlive);
    }

    [Fact]
    public async Task A_closed_mini_player_does_not_stay_in_memory()
    {
        var closed = await _session.WithWindowAsync(MainWindowWithLibrary, window =>
        {
            var main = (MainWindow)window;
            var windows = new List<WeakReference>();
            for (var i = 0; i < 3; i++)
            {
                windows.Add(OpenAndClose(main));
            }

            // The page a closed mini-player would react to by starting its meter again.
            main.ViewModel.CurrentLcdPage = MainWindowViewModel.LcdPage.Vu;
            UxSession.Settle();
            main.ViewModel.CurrentLcdPage = MainWindowViewModel.LcdPage.Playback;
            UxSession.Settle();
            return windows;
        });

        Assert.Equal(0, await StillAliveAsync(closed));
    }

    [Fact]
    public async Task A_mini_player_closed_while_its_meter_runs_does_not_stay_in_memory()
    {
        var closed = await _session.WithWindowAsync(MainWindowWithLibrary, window =>
        {
            var main = (MainWindow)window;
            return new List<WeakReference>
            {
                OpenAndClose(main, vm => vm.CurrentLcdPage = MainWindowViewModel.LcdPage.Vu),
            };
        });

        Assert.Equal(0, await StillAliveAsync(closed));
    }

    private const string LongTitle = "A Title That Is Much Too Long To Fit In The Display Of Any Player Window, However Wide That Window Is Drawn, And Then Some More Words After That";

    /// <summary>
    /// Where a title sits in its line of the display: the space left of it and right of it.
    /// A negative number is a part of the title that is cut off.
    /// </summary>
    private static (double Left, double Right) TitlePlace(Window window, string title)
    {
        var lcd = window.GetVisualDescendants().OfType<OrgZ.Controls.LcdDisplay>().First(d => d.IsEffectivelyVisible);
        var line = lcd.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == title && t.IsEffectivelyVisible);
        var box = line.GetVisualAncestors().OfType<Border>().First();
        var left = line.TranslatePoint(default, box)!.Value.X;
        return (left, box.Bounds.Width - left - line.Bounds.Width);
    }

    /// <summary>A short title, a long one, a short one again; where each sat.</summary>
    private static ((double Left, double Right) Long, (double Left, double Right) Short) ShowTitles(Window window, MainWindowViewModel vm)
    {
        // The first title brings the two lines on screen; the next two change only the text.
        vm.CurrentTrackLine1 = "First";
        vm.CurrentTrackLine2 = "Artist";
        UxSession.Settle();

        vm.CurrentTrackLine1 = LongTitle;
        UxSession.Settle();
        var longPlace = TitlePlace(window, LongTitle);

        vm.CurrentTrackLine1 = "Short";
        UxSession.Settle();
        return (longPlace, TitlePlace(window, "Short"));
    }

    private static void AssertTitlesPlaced(((double Left, double Right) Long, (double Left, double Right) Short) places)
    {
        // A title that does not fit starts at the left edge, so its first letter shows.
        Assert.InRange(places.Long.Left, -0.5, 0.5);
        Assert.True(places.Long.Right < -100, $"The long title fits the display ({places.Long.Right:0.#} to spare); the test needs a longer one");

        // A title that fits sits in the middle.
        Assert.True(places.Short.Left > 10, $"The short title starts {places.Short.Left:0.#} from the left edge");
        Assert.InRange(places.Short.Left - places.Short.Right, -1.0, 1.0);
    }

    [Fact]
    public async Task The_mini_player_display_places_each_new_title()
    {
        var places = await _session.WithWindowAsync(MainWindowWithLibrary, window =>
        {
            var main = (MainWindow)window;
            MiniPlayerWindow? mini = null;
            using (Window.WindowOpenedEvent.AddClassHandler<MiniPlayerWindow>((opened, _) => mini = opened))
            {
                main.ViewModel.ToggleMiniPlayer();
                UxSession.Settle();
            }

            try
            {
                return ShowTitles(mini!, main.ViewModel);
            }
            finally
            {
                mini!.Close();
                UxSession.Settle();
            }
        });

        AssertTitlesPlaced(places);
    }

    [Fact]
    public async Task The_main_window_display_places_each_new_title_after_a_mini_player_closed()
    {
        var places = await _session.WithWindowAsync(MainWindowWithLibrary, window =>
        {
            var main = (MainWindow)window;
            OpenAndClose(main);
            return ShowTitles(main, main.ViewModel);
        });

        AssertTitlesPlaced(places);
    }

    [Fact]
    public async Task The_main_window_is_back_after_the_mini_player_closes()
    {
        var visible = await _session.WithWindowAsync(MainWindowWithLibrary, window =>
        {
            var main = (MainWindow)window;
            var hiddenWhileOpen = false;
            OpenAndClose(main, _ => hiddenWhileOpen = !main.IsVisible);
            return (hiddenWhileOpen, main.IsVisible);
        });

        Assert.True(visible.hiddenWhileOpen, "The mini-player did not take the main window's place");
        Assert.True(visible.IsVisible, "The main window did not come back");
    }
}
