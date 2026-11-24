// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OrgZ.Controls;
using OrgZ.ViewModels;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// The two small dialogs that are built in code: Add Radio Station and Add RSS Feed. Each test
/// presses the real button that opens the dialog, types into it, presses a key, and reads the
/// result where the app keeps it.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class AddDialogsTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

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

    /// <summary>Presses the button and returns the window that comes up.</summary>
    private static Window OpenBy(Button button)
    {
        Window? opened = null;
        using (Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => opened ??= window))
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitUntil(() => opened is not null, "the dialog");
        }

        return opened!;
    }

    /// <summary>Presses the key. Returns whether the dialog closed; closes it when it did not.</summary>
    private static bool Press(Window dialog, PhysicalKey key)
    {
        dialog.KeyPressQwerty(key, RawInputModifiers.None);
        UxSession.Settle();

        if (!dialog.IsVisible)
        {
            return true;
        }

        dialog.KeyReleaseQwerty(key, RawInputModifiers.None);
        UxSession.Settle();
        return !dialog.IsVisible;
    }

    private static string Buttons(Window dialog)
        => string.Join(", ", dialog.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).Select(b => b.Content as string));

    /// <summary>The background a dialog of the app has, read from a real one.</summary>
    private static string? HouseBackground(Window owner)
    {
        var reference = new ConfirmDialog("Reference", "A dialog of the app.", "OK");
        reference.Show(owner);
        UxSession.Settle();
        var background = reference.Background?.ToString();
        reference.Close();
        UxSession.Settle();
        return background;
    }

    // ── Add Radio Station ─────────────────────────────────────

    private static MainWindow MainWindowOnRadio()
    {
        var window = new MainWindow(screenshotMode: true);
        var vm = window.ViewModel;
        vm.SetItems(UxSession.SampleLibrary());
        vm.SelectedSidebarItem = vm.LibraryItems.First(i => i.ViewConfigKey == "Radio");
        vm.RefreshView();
        vm.UpdateData();
        return window;
    }

    private static List<string> StationsTheUserAdded()
        => MediaCache.LoadAll().Where(i => i.Kind == MediaKind.Radio && i.Source == "user").Select(i => $"{i.Title} <{i.StreamUrl}>").ToList();

    private sealed record StationResult(bool Closed, List<string> Stations, string Buttons, string? Background, string? HouseBackground, string? Problem);

    private Task<StationResult> AddStationAsync(string url, PhysicalKey key) => _session.WithWindowAsync(MainWindowOnRadio, window =>
    {
        var open = window.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && ToolTip.GetTip(b) as string == "Add User Station");
        var dialog = OpenBy(open);

        var boxes = dialog.GetVisualDescendants().OfType<TextBox>().ToList();
        boxes[0].Text = "Night Drive FM";
        boxes[1].Text = url;
        boxes[1].Focus();
        UxSession.Settle();

        var buttons = Buttons(dialog);
        var background = dialog.Background?.ToString();

        var closed = Press(dialog, key);
        var problem = closed ? null : dialog.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.FindAncestorOfType<Button>() is null && t.FindAncestorOfType<TextBox>() is null && t.FindAncestorOfType<ComboBox>() is null).Select(t => t.Text).LastOrDefault(t => !string.IsNullOrEmpty(t));
        if (!closed)
        {
            dialog.Close();
            UxSession.Settle();
        }

        return new StationResult(closed, StationsTheUserAdded(), buttons, background, HouseBackground(window), problem);
    });

    [Fact]
    public async Task Enter_in_Add_Radio_Station_adds_the_station()
    {
        var result = await AddStationAsync("https://stream.example/night-drive", PhysicalKey.Enter);

        Assert.True(result.Closed, "Enter did not close the dialog");
        Assert.Equal(["Night Drive FM <https://stream.example/night-drive>"], result.Stations);
    }

    [Fact]
    public async Task Escape_in_Add_Radio_Station_adds_nothing()
    {
        var result = await AddStationAsync("https://stream.example/night-drive", PhysicalKey.Escape);

        Assert.True(result.Closed, "Escape did not close the dialog");
        Assert.Empty(result.Stations);
    }

    [Fact]
    public async Task Enter_with_a_bad_address_keeps_Add_Radio_Station_open_and_says_why()
    {
        var result = await AddStationAsync("not an address", PhysicalKey.Enter);

        Assert.False(result.Closed, "Enter closed the dialog on a bad address");
        Assert.Equal("Enter a valid http(s) stream URL.", result.Problem);
        Assert.Empty(result.Stations);
    }

    [Fact]
    public async Task Add_Radio_Station_has_the_button_row_and_the_look_of_the_other_dialogs()
    {
        var result = await AddStationAsync("https://stream.example/night-drive", PhysicalKey.Escape);

        Assert.Equal("Add, Cancel", result.Buttons);
        Assert.NotNull(result.HouseBackground);
        Assert.Equal(result.HouseBackground, result.Background);
    }

    // ── Add RSS Feed ──────────────────────────────────────────

    private sealed record FeedResult(bool Closed, List<string> AskedFor, string Buttons, string? Background, string? HouseBackground);

    private Task<FeedResult> AddFeedAsync(string url, PhysicalKey key)
    {
        var askedFor = new List<string>();

        return _session.WithWindowAsync(() =>
        {
            // The view alone, on a view model whose two ways out to the network are closed.
            var vm = new PodcastsViewModel
            {
                FeedLookup = (asked, _) =>
                {
                    askedFor.Add(asked);
                    return Task.FromResult<PodcastFeed?>(null);
                },
                DirectFetch = (_, _) => Task.FromException<OrgZ.Services.Podcast.DirectFeed.Result>(new HttpRequestException("No network in this test.")),
            };
            vm.ReloadSubscriptions();

            return new Window { Width = 800, Height = 500, Content = new PodcastsSubscriptionsView { DataContext = vm } };
        }, window =>
        {
            var open = window.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Add RSS Feed…");
            var dialog = OpenBy(open);

            var box = dialog.GetVisualDescendants().OfType<TextBox>().First();
            box.Text = url;
            box.Focus();
            UxSession.Settle();

            var buttons = Buttons(dialog);
            var background = dialog.Background?.ToString();

            var closed = Press(dialog, key);
            if (!closed)
            {
                dialog.Close();
                UxSession.Settle();
            }

            return new FeedResult(closed, askedFor, buttons, background, HouseBackground(window));
        });
    }

    [Fact]
    public async Task Enter_in_Add_RSS_Feed_looks_the_feed_up()
    {
        var result = await AddFeedAsync("https://feeds.example/show.xml", PhysicalKey.Enter);

        Assert.True(result.Closed, "Enter did not close the dialog");
        Assert.Equal(["https://feeds.example/show.xml"], result.AskedFor);
    }

    [Fact]
    public async Task Escape_in_Add_RSS_Feed_looks_nothing_up()
    {
        var result = await AddFeedAsync("https://feeds.example/show.xml", PhysicalKey.Escape);

        Assert.True(result.Closed, "Escape did not close the dialog");
        Assert.Empty(result.AskedFor);
    }

    [Fact]
    public async Task Add_RSS_Feed_has_the_button_row_and_the_look_of_the_other_dialogs()
    {
        var result = await AddFeedAsync("https://feeds.example/show.xml", PhysicalKey.Escape);

        Assert.Equal("Add, Cancel", result.Buttons);
        Assert.NotNull(result.HouseBackground);
        Assert.Equal(result.HouseBackground, result.Background);
    }
}
