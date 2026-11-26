// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OrgZ.Controls;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// The rating in Get Info is the five stars of the Rating column, and a click on a star sets
/// it. Each test opens the real dialog on a real audio file, clicks with the mouse, and reads
/// the rating back from the library database and from the file's tag.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class GetInfoRatingTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    /// <summary>A real WAV that TagLib can open and tag, as a library track.</summary>
    private MediaItem Track(string name, int? rating)
    {
        var path = Path.Combine(_session.Root, "library", name + ".wav");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        const int dataBytes = 64;
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
        using (var w = new BinaryWriter(fs))
        {
            w.Write("RIFF"u8.ToArray());
            w.Write(36 + dataBytes);
            w.Write("WAVE"u8.ToArray());
            w.Write("fmt "u8.ToArray());
            w.Write(16);
            w.Write((short)1);
            w.Write((short)2);
            w.Write(44100);
            w.Write(44100 * 4);
            w.Write((short)4);
            w.Write((short)16);
            w.Write("data"u8.ToArray());
            w.Write(dataBytes);
            w.Write(new byte[dataBytes]);
        }

        if (rating is not null)
        {
            Assert.True(TagRating.WriteToFile(path, rating));
        }

        var track = new MediaItem
        {
            Id = path,
            Kind = MediaKind.Music,
            Title = name,
            Artist = "Night Drive",
            FilePath = path,
            FileName = name + ".wav",
            Extension = ".wav",
            Rating = rating,
            IsAnalyzed = true,
        };

        MediaCache.UpsertMusic(track);
        return track;
    }

    /// <summary>The rating the library database holds for a track.</summary>
    private static int? RatingInLibrary(MediaItem track) => MediaCache.LoadAll().Single(row => row.Id == track.Id).Rating;

    /// <summary>The rating in the file's own tag.</summary>
    private static int? RatingInFile(MediaItem track)
    {
        using var file = TagLib.File.Create(track.FilePath!);
        return TagRating.Read(file);
    }

    /// <summary>The file's tag is written after the dialog closes; waits until it holds the expected rating.</summary>
    private static void WaitForRatingInFile(MediaItem track, int? expected)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int? found;

        while ((found = RatingInFile(track)) != expected)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"The file's tag holds {found?.ToString() ?? "no rating"}, not {expected?.ToString() ?? "no rating"}");
            Thread.Sleep(50);
        }
    }

    private static RatingStars OpenOptionsTab(Window window)
    {
        var tabs = window.GetVisualDescendants().OfType<TabControl>().First();
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().First(tab => tab.Header as string == "Options");
        UxSession.Settle();

        return window.GetVisualDescendants().OfType<RatingStars>().Single(stars => stars.IsEffectivelyVisible);
    }

    /// <summary>A left click at a point of the stars, given from the control's left edge.</summary>
    private static void ClickStarsAt(Window window, RatingStars stars, double x)
    {
        var point = stars.TranslatePoint(new Point(x, stars.Bounds.Height / 2), window) ?? throw new InvalidOperationException("The stars are not on screen");
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        UxSession.Settle();
    }

    /// <summary>The middle of a star, 1 to 5. The control is five stars wide with no margin.</summary>
    private static double MiddleOfStar(RatingStars stars, int star) => (stars.Bounds.Width / 5 * (star - 1)) + (stars.Bounds.Width / 10);

    private static void Click(Window window, string label)
    {
        var button = window.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == label);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UxSession.Settle();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Get_Info_shows_the_tracks_rating_as_the_stars_of_the_Rating_column(int? rating)
    {
        var track = Track("Downhill", rating);

        var shown = await _session.WithWindowAsync(() => new MediaInfoDialog(track, [track]), window => OpenOptionsTab(window).Rating);

        Assert.Equal(rating, shown);
    }

    [Fact]
    public async Task A_click_on_a_star_then_OK_gives_the_track_that_rating()
    {
        var track = Track("Downhill", 2);

        await _session.WithWindowAsync(() => new MediaInfoDialog(track, [track]), window =>
        {
            var stars = OpenOptionsTab(window);
            ClickStarsAt(window, stars, MiddleOfStar(stars, 5));

            // Nothing is stored before OK.
            Assert.Equal(2, RatingInLibrary(track));

            Click(window, "OK");
            return true;
        });

        Assert.Equal(5, track.Rating);
        Assert.Equal(5, RatingInLibrary(track));
        WaitForRatingInFile(track, 5);
    }

    [Fact]
    public async Task A_click_on_the_rating_the_track_has_clears_it()
    {
        var track = Track("Downhill", 3);

        await _session.WithWindowAsync(() => new MediaInfoDialog(track, [track]), window =>
        {
            var stars = OpenOptionsTab(window);
            ClickStarsAt(window, stars, MiddleOfStar(stars, 3));
            Click(window, "OK");
            return true;
        });

        Assert.Null(track.Rating);
        Assert.Null(RatingInLibrary(track));
        WaitForRatingInFile(track, null);
    }

    [Fact]
    public async Task A_click_on_a_star_then_Cancel_keeps_the_rating()
    {
        var track = Track("Downhill", 2);

        await _session.WithWindowAsync(() => new MediaInfoDialog(track, [track]), window =>
        {
            var stars = OpenOptionsTab(window);
            ClickStarsAt(window, stars, MiddleOfStar(stars, 5));
            Click(window, "Cancel");
            return true;
        });

        Assert.Equal(2, track.Rating);
        Assert.Equal(2, RatingInLibrary(track));
        Assert.Equal(2, RatingInFile(track));
    }

    [Fact]
    public async Task A_click_in_the_gap_after_a_star_counts_for_that_star()
    {
        var track = Track("Downhill", null);

        var shown = await _session.WithWindowAsync(() => new MediaInfoDialog(track, [track]), window =>
        {
            var stars = OpenOptionsTab(window);

            // Half a pixel before the fourth star begins: no star is drawn there.
            ClickStarsAt(window, stars, (stars.Bounds.Width + 1) / 5 * 3 - 0.5);
            return stars.Rating;
        });

        Assert.Equal(3, shown);
    }

    [Fact]
    public async Task The_rating_entries_of_the_row_menu_are_the_same_stars_and_do_not_take_a_click()
    {
        var entries = await _session.WithWindowAsync(() =>
        {
            var window = new MainWindow(screenshotMode: true);
            var vm = window.ViewModel;
            vm.SetItems(UxSession.SampleLibrary());
            vm.SelectedSidebarItem = vm.LibraryItems.First(i => i.ViewConfigKey == "Music");
            vm.RefreshView();
            vm.UpdateData();
            return window;
        }, window =>
        {
            var grid = window.GetVisualDescendants().OfType<DataGrid>().First(g => g.IsEffectivelyVisible && g.Name == "MediaDataGrid");
            var row = grid.GetVisualDescendants().OfType<DataGridRow>().First(r => r.Index == 0);
            var point = row.TranslatePoint(new Point(120, row.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            UxSession.Settle();

            var rating = grid.ContextMenu!.Items.OfType<MenuItem>().First(i => i.Header as string == "Rating");
            rating.Open();
            UxSession.Settle();

            var found = rating.Items.OfType<MenuItem>()
                .Select(i => i.Header is RatingStars stars
                    ? $"{stars.Rating} stars, {(stars.IsEditable ? "takes a click" : "shows only")}, read out as \"{Avalonia.Automation.AutomationProperties.GetName(i)}\""
                    : $"text \"{i.Header}\"")
                .ToList();

            rating.Close();
            grid.ContextMenu.Close();
            UxSession.Settle();
            return found;
        });

        Assert.Equal(
        [
            "text \"No Rating\"",
            "1 stars, shows only, read out as \"1 star\"",
            "2 stars, shows only, read out as \"2 stars\"",
            "3 stars, shows only, read out as \"3 stars\"",
            "4 stars, shows only, read out as \"4 stars\"",
            "5 stars, shows only, read out as \"5 stars\"",
        ], entries);
    }
}
