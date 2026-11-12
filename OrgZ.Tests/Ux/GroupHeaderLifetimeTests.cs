// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// A grouped view (Radio, by genre) draws a header for each group. The main window lives as
/// long as the app, so a header it holds on to after its view was left never goes away. The
/// test goes in and out of the Radio view on the real main window and asks the runtime how
/// many of the headers it has drawn still exist.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class GroupHeaderLifetimeTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    private const int Genres = 8;

    private static MainWindow MainWindowWithStations()
    {
        var window = new MainWindow(screenshotMode: true);
        var library = UxSession.SampleLibrary();
        for (var genre = 0; genre < Genres; genre++)
        {
            for (var station = 0; station < 2; station++)
            {
                library.Add(new MediaItem
                {
                    Id = $"radio:extra-{genre}-{station}",
                    Kind = MediaKind.Radio,
                    Title = $"Station {genre}.{station}",
                    Tags = $"genre {genre}",
                    Country = "Canada",
                    CountryCode = "CA",
                    Bitrate = 128,
                    Codec = "audio/mpeg",
                    StreamUrl = "https://example.invalid/stream",
                });
            }
        }

        window.ViewModel.SetItems(library);
        return window;
    }

    private static void Go(MainWindow window, string view)
    {
        var vm = window.ViewModel;
        vm.SelectedSidebarItem = vm.LibraryItems.First(i => i.ViewConfigKey == view);
        vm.RefreshView();
        vm.UpdateData();
        UxSession.Settle();
    }

    /// <summary>Adds the group headers on screen that are not in <paramref name="seen"/> yet. Returns how many are on screen.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int NoteHeaders(MainWindow window, List<WeakReference> seen)
    {
        var onScreen = window.GetVisualDescendants().OfType<DataGridRowGroupHeader>().Where(h => h.IsEffectivelyVisible).ToList();
        foreach (var header in onScreen)
        {
            if (!seen.Any(s => ReferenceEquals(s.Target, header)))
            {
                seen.Add(new WeakReference(header));
            }
        }

        return onScreen.Count;
    }

    private static bool Shows(Window window, string text) => window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text && t.IsEffectivelyVisible);

    private static void ClickExpander(MainWindow main, string genre)
    {
        var header = main.GetVisualDescendants().OfType<DataGridRowGroupHeader>()
            .First(h => h.IsEffectivelyVisible && h.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains(genre, StringComparison.OrdinalIgnoreCase) == true));
        var expander = header.GetVisualDescendants().OfType<ToggleButton>().First();
        var point = expander.TranslatePoint(new Point(expander.Bounds.Width / 2, expander.Bounds.Height / 2), main)!.Value;
        main.MouseDown(point, MouseButton.Left);
        main.MouseUp(point, MouseButton.Left);
        UxSession.Settle();
    }

    /// <summary>
    /// What the window watches the headers for: a group a person opens is open again on the
    /// next visit to the view. Two groups are opened. The first holds the top row on screen,
    /// and coming back to a view scrolls to that row, which opens its group whether or not
    /// anything remembered it. The second group is open again only if it was remembered.
    /// </summary>
    [Fact]
    public async Task A_group_that_was_opened_is_open_again_on_the_next_visit()
    {
        var shown = await _session.WithWindowAsync(MainWindowWithStations, window =>
        {
            var main = (MainWindow)window;
            Go(main, "Radio");
            var before = Shows(main, "Station 5.0");

            ClickExpander(main, "genre 2");
            ClickExpander(main, "genre 5");
            var opened = Shows(main, "Station 5.0");

            Go(main, "Music");
            Go(main, "Radio");
            return (before, opened, After: Shows(main, "Station 5.0"), Other: Shows(main, "Station 7.0"));
        });

        Assert.False(shown.before, "The group was open before anyone opened it");
        Assert.True(shown.opened, "A click on the group's expander did not open it");
        Assert.True(shown.After, "The group was closed again on the next visit");
        Assert.False(shown.Other, "A group nobody opened was open on the next visit");
    }

    [Fact]
    public async Task Group_headers_of_a_view_that_was_left_do_not_pile_up()
    {
        const int visits = 6;

        var (seen, perVisit) = await _session.WithWindowAsync(MainWindowWithStations, window =>
        {
            var main = (MainWindow)window;
            var headers = new List<WeakReference>();
            var onScreen = 0;
            for (var visit = 0; visit < visits; visit++)
            {
                Go(main, "Radio");
                onScreen = NoteHeaders(main, headers);
                Go(main, "Music");
            }

            return (headers, onScreen);
        });

        Assert.True(perVisit >= Genres, $"The Radio view drew {perVisit} group headers; the test needs at least {Genres}");

        for (var attempt = 0; attempt < 10; attempt++)
        {
            await HeadlessUi.RunAsync(UxSession.Settle);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        var alive = seen.Count(s => s.IsAlive);

        // One visit's worth may stay: the grid keeps headers to use again. More than that is
        // headers of views that were left, held by something that outlives them.
        Assert.True(alive <= perVisit, $"{alive} group headers still exist after {visits} visits that drew {perVisit} each ({seen.Count} different headers were drawn)");
    }
}
