// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// What a person types in Get Info is stored where the item keeps it: a track's tags in the
/// file and the library database, a station the user added in the database, the name of a
/// bundled station in the radio state. Each test works the real dialog on a real audio file
/// or a real database row, presses the real button, and reads the result back from disk.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class GetInfoEditTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    /// <summary>A real WAV that TagLib can open and tag, as a library track.</summary>
    private MediaItem Track(string name)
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

        var track = new MediaItem
        {
            Id = path,
            Kind = MediaKind.Music,
            Title = name,
            Artist = "Night Drive",
            Album = "First Light",
            FilePath = path,
            FileName = name + ".wav",
            Extension = ".wav",
            IsAnalyzed = true,
        };

        MediaCache.UpsertMusic(track);
        return track;
    }

    private static MediaItem InLibrary(MediaItem item) => MediaCache.LoadAll().Single(row => row.Id == item.Id);

    private static T Box<T>(Window window, string name) where T : Control
        => window.FindControl<T>(name) ?? throw new InvalidOperationException($"Get Info has no {typeof(T).Name} named {name}");

    private static void Type(Window window, string box, string text) => Box<TextBox>(window, box).Text = text;

    private static void Click(Window window, string label)
    {
        window.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UxSession.Settle();
    }

    private Task EditAsync(MediaItem item, List<MediaItem> list, Action<Window> edit, string button) => _session.WithWindowAsync(() => new MediaInfoDialog(item, list), window =>
    {
        edit(window);
        UxSession.Settle();
        Click(window, button);
        return true;
    });

    private static void TypeATrack(Window window)
    {
        Type(window, "InfoName", "  Uphill  ");
        Type(window, "InfoArtist", "The Climbers");
        Type(window, "InfoAlbum", "Second Wind");
        Type(window, "InfoYear", "1997");
        Type(window, "InfoTrack", "3");
        Type(window, "InfoTotalTracks", "12");
        Type(window, "InfoDisc", "1");
        Type(window, "InfoTotalDiscs", "2");
        Type(window, "InfoGenre", "Downtempo");
        Type(window, "InfoComposer", "A. Writer");
        Type(window, "InfoComments", "From the cassette.");
        Type(window, "InfoBPM", "96");
    }

    [Fact]
    public async Task What_is_typed_on_the_Info_tab_is_in_the_file_after_OK()
    {
        var track = Track("Downhill");

        await EditAsync(track, [track], TypeATrack, "OK");

        using var file = TagLib.File.Create(track.FilePath!);
        Assert.Equal("Uphill", file.Tag.Title);
        Assert.Equal("The Climbers", file.Tag.FirstPerformer);
        Assert.Equal("Second Wind", file.Tag.Album);
        Assert.Equal(1997u, file.Tag.Year);
        Assert.Equal(3u, file.Tag.Track);
        Assert.Equal(12u, file.Tag.TrackCount);
        Assert.Equal(1u, file.Tag.Disc);
        Assert.Equal(2u, file.Tag.DiscCount);
        Assert.Equal("Downtempo", file.Tag.FirstGenre);
        Assert.Equal("A. Writer", file.Tag.FirstComposer);
        Assert.Equal("From the cassette.", file.Tag.Comment);
        Assert.Equal(96u, file.Tag.BeatsPerMinute);
    }

    [Fact]
    public async Task What_is_typed_on_the_Info_tab_is_in_the_library_after_OK()
    {
        var track = Track("Downhill");

        await EditAsync(track, [track], TypeATrack, "OK");

        var row = InLibrary(track);
        Assert.Equal(("Uphill", "The Climbers", "Second Wind"), (row.Title, row.Artist, row.Album));
        Assert.Equal((1997u, 3u, 12u, 1u, 2u), (row.Year, row.Track, row.TotalTracks, row.Disc, row.TotalDiscs));
        Assert.Equal(("Downtempo", "A. Writer", "From the cassette.", 96u), (row.Genre, row.Composer, row.Comment, row.Bpm));
    }

    [Fact]
    public async Task An_emptied_box_and_a_number_box_with_no_number_store_no_value()
    {
        var track = Track("Downhill");
        await EditAsync(track, [track], TypeATrack, "OK");

        await EditAsync(track, [track], window =>
        {
            Type(window, "InfoArtist", "   ");
            Type(window, "InfoGenre", "");
            Type(window, "InfoYear", "next year");
            Type(window, "InfoTrack", "0");
            Type(window, "InfoBPM", "-4");
        }, "OK");

        var row = InLibrary(track);
        Assert.Null(row.Artist);
        Assert.Null(row.Genre);

        // A file with no year has the year 0 when it is read back: that is "no value" for a
        // number throughout the library, for a scanned file too.
        Assert.Equal((0u, 0u, 0u), (row.Year ?? 0, row.Track ?? 0, row.Bpm ?? 0));

        // The boxes that were left alone keep what they had.
        Assert.Equal(("Uphill", "Second Wind", 12u), (row.Title, row.Album, row.TotalTracks));

        using var file = TagLib.File.Create(track.FilePath!);
        Assert.Null(file.Tag.FirstPerformer);
        Assert.Equal(0u, file.Tag.Year);
    }

    [Fact]
    public async Task Cancel_leaves_the_file_and_the_library_as_they_were()
    {
        var track = Track("Downhill");

        await EditAsync(track, [track], TypeATrack, "Cancel");

        Assert.Equal(("Downhill", "Night Drive", "First Light"), (track.Title, track.Artist, track.Album));
        var row = InLibrary(track);
        Assert.Equal(("Downhill", "Night Drive", "First Light", null), (row.Title, row.Artist, row.Album, row.Year));

        using var file = TagLib.File.Create(track.FilePath!);
        Assert.Null(file.Tag.Title);
        Assert.Equal(0u, file.Tag.Year);
    }

    [Fact]
    public async Task Next_stores_the_track_it_leaves()
    {
        var first = Track("Downhill");
        var second = Track("Plateau");

        await EditAsync(first, [first, second], window =>
        {
            Type(window, "InfoName", "Uphill");
            Click(window, "Next");

            // The dialog is on the second track now, and Cancel is for that one only.
            Assert.Equal("Plateau", Box<TextBox>(window, "InfoName").Text);
            Type(window, "InfoName", "Not kept");
        }, "Cancel");

        Assert.Equal("Uphill", InLibrary(first).Title);
        Assert.Equal("Plateau", InLibrary(second).Title);

        using var file = TagLib.File.Create(first.FilePath!);
        Assert.Equal("Uphill", file.Tag.Title);
    }

    [Fact]
    public async Task The_Options_tab_is_stored_in_the_library_after_OK()
    {
        var track = Track("Downhill");

        await EditAsync(track, [track], window =>
        {
            Box<Slider>(window, "VolumeAdjustmentSlider").Value = 40;
            Box<CheckBox>(window, "UseStartTimeCheck").IsChecked = true;
            Type(window, "StartTimeBox", "0:12");
            Box<CheckBox>(window, "UseStopTimeCheck").IsChecked = true;
            Type(window, "StopTimeBox", "1:30");
        }, "OK");

        var row = InLibrary(track);
        Assert.Equal(40, row.VolumeAdjustment);
        Assert.Equal((true, TimeSpan.FromSeconds(12)), (row.UseStartTime, row.StartTime));
        Assert.Equal((true, TimeSpan.FromSeconds(90)), (row.UseStopTime, row.StopTime));
    }

    private static MediaItem UserStation()
    {
        var station = new MediaItem
        {
            Id = "user:" + Guid.NewGuid().ToString("N"),
            Kind = MediaKind.Radio,
            Source = "user",
            Title = "Harbour FM",
            StreamUrl = "https://stream.example/harbour",
            Tags = "Ambient",
        };

        RadioStore.UpsertRadioStations([station]);
        return station;
    }

    [Fact]
    public async Task A_station_the_user_added_keeps_everything_typed_on_its_tab()
    {
        var station = UserStation();

        await EditAsync(station, [station], window =>
        {
            Type(window, "RadioInfoName", " Harbour Radio ");
            Type(window, "RadioInfoStreamUrl", " https://stream.example/harbour-hq ");
            Type(window, "RadioInfoTags", "Jazz");
            Type(window, "RadioInfoHomepage", "https://harbour.example");
        }, "OK");

        var row = InLibrary(station);
        Assert.Equal(("Harbour Radio", "https://stream.example/harbour-hq", "Jazz", "https://harbour.example"), (row.Title, row.StreamUrl, row.Tags, row.HomepageUrl));
    }

    [Fact]
    public async Task A_stream_address_that_is_not_an_address_does_not_replace_the_one_that_plays()
    {
        var station = UserStation();

        await EditAsync(station, [station], window => Type(window, "RadioInfoStreamUrl", "harbour, the good one"), "OK");

        Assert.Equal("https://stream.example/harbour", InLibrary(station).StreamUrl);
    }

    [Fact]
    public async Task A_new_name_for_a_bundled_station_is_kept_in_the_radio_state_and_no_row_is_made_for_it()
    {
        // A bundled station is in memory only: the catalogue is loaded at each start.
        var station = new MediaItem
        {
            Id = "bundled:harbour",
            Kind = MediaKind.Radio,
            Source = "bundled",
            Title = "Harbour FM",
            StreamUrl = "https://stream.example/harbour",
        };

        await EditAsync(station, [station], window => Type(window, "RadioInfoName", "My Harbour"), "OK");

        Assert.Equal("My Harbour", RadioStore.LoadRadioState()[station.Id].TitleOverride);
        Assert.DoesNotContain(MediaCache.LoadAll(), row => row.Id == station.Id);
    }
}
