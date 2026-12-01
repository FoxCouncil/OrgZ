// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Net;
using System.Net.Sockets;

namespace OrgZ.Tests.Ux;

/// <summary>
/// Radio in the real main window. The station is a web server on this computer that sends
/// sound with no end and puts track titles in the stream as real stations do; the app
/// connects to it with its own radio client, decodes it with the real ffmpeg program, and
/// plays it into an output that keeps what it is given.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class RadioPlaybackTests : IDisposable
{
    private const int Rate = CountingSound.Rate;
    private const int OtherStation = 4_000_000;

    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    private static void NeedsFfmpeg() => Skip.IfNot(FfmpegSource.IsAvailable, "No ffmpeg program on this system: not in the tools folder of the test host and not on the path.");

    private static MediaItem Station(string name, string url, string tags = "Eurobeat")
        => new()
        {
            Id = $"radio:{name}",
            Kind = MediaKind.Radio,
            Title = name,
            Tags = tags,
            Country = "Japan",
            CountryCode = "JP",
            Codec = "audio/wav",
            StreamUrl = url,
        };

    private Task InRadioAsync(IReadOnlyList<MediaItem> items, Action<PlaybackWindow> body) => PlaybackWindow.RunAsync(_session, items, "Radio", body);

    /// <summary>The sound since the outputs were last emptied is a run of the station's frames with none lost: each is the one after the last.</summary>
    private static void AssertUnbrokenRun(List<int> heard, int stationFirstFrame)
    {
        Assert.NotEmpty(heard);
        Assert.Equal(CountingSound.AsHeard(heard[0] >> 8, heard.Count), heard);
        Assert.InRange(heard[0] >> 8, stationFirstFrame, stationFirstFrame + (Rate * 600));
    }

    [SkippableFact]
    public async Task A_station_is_heard_and_the_display_shows_the_track_the_stream_names()
    {
        NeedsFfmpeg();
        using var station = new LoopbackStation { Title = "The Band - Night Drive" };
        var item = Station("Akina FM", station.Url);

        await InRadioAsync([item], app =>
        {
            app.Vm.PlayRadioStation(item);
            app.Until(() => app.Sink.Count > Rate / 2 && app.Shows("Night Drive"), "sound, and the title on the display");

            Assert.True(app.Shows("The Band"), "the display does not show the artist");
            Assert.Equal("Playing: The Band - Night Drive", app.Status);
            Assert.Equal("LIVE", app.Vm.CurrentTrackDuration);
            Assert.False(app.Vm.IsSeekEnabled);
            Assert.False(app.Vm.IsPlaybackLoading);

            // The station's sound from its first frame, as it was sent.
            var heard = app.Sink.Everything();
            Assert.Equal(CountingSound.AsHeard(0, heard.Count), heard);
        });
    }

    [SkippableFact]
    public async Task A_station_that_names_no_tracks_shows_its_own_name_and_kind()
    {
        NeedsFfmpeg();
        using var station = new LoopbackStation(titles: false);
        var item = Station("Akina FM", station.Url, tags: "Eurobeat,Dance");

        await InRadioAsync([item], app =>
        {
            app.Vm.PlayRadioStation(item);
            app.Until(() => app.Sink.Count > Rate / 2, "sound");

            Assert.True(app.Shows("Akina FM"), "the display does not show the station");
            Assert.True(app.Shows("Eurobeat · Dance"), "the display does not show the station's kind of music");
            Assert.Equal("Playing", app.Status);
            Assert.Equal("LIVE", app.Vm.CurrentTrackDuration);
        });
    }

    [SkippableFact]
    public async Task When_the_station_goes_to_its_next_track_the_display_follows()
    {
        NeedsFfmpeg();
        using var station = new LoopbackStation { Title = "The Band - Night Drive" };
        var item = Station("Akina FM", station.Url);

        await InRadioAsync([item], app =>
        {
            app.Vm.PlayRadioStation(item);
            app.Until(() => app.Shows("Night Drive"), "the first title");

            station.Title = "Other Band - Song Two";
            app.Until(() => app.Shows("Song Two"), "the second title");

            Assert.True(app.Shows("Other Band"), "the display does not show the second artist");
            Assert.False(app.Shows("Night Drive"), "the display still shows the first title");
            Assert.Equal("Playing: Other Band - Song Two", app.Status);
        });
    }

    [SkippableFact]
    public async Task The_play_button_stops_a_station_and_closes_its_connection_and_tunes_in_again()
    {
        NeedsFfmpeg();
        using var station = new LoopbackStation { Title = "The Band - Night Drive" };
        var item = Station("Akina FM", station.Url);

        await InRadioAsync([item], app =>
        {
            app.Vm.PlayRadioStation(item);
            app.Until(() => app.Sink.Count > Rate / 4, "sound");
            Assert.Equal(1, station.Open);

            app.Vm.ButtonPlayPause();
            app.Until(() => app.Status == "Stopped" && station.Open == 0, "the stop, and the connection closed");
            var stoppedAt = app.Sink.Count;
            app.For(400);
            Assert.Equal(stoppedAt, app.Sink.Count);

            app.Vm.ButtonPlayPause();
            app.Until(() => app.Sink.SinceFlush().Count > Rate / 4, "sound again");

            Assert.Equal(2, station.Connections);
            Assert.Equal(1, station.Open);
            AssertUnbrokenRun(app.Sink.SinceFlush(), 0);
        });
    }

    [SkippableFact]
    public async Task Another_station_takes_the_place_of_the_first_and_the_first_is_closed()
    {
        NeedsFfmpeg();
        using var first = new LoopbackStation { Title = "The Band - Night Drive" };
        using var second = new LoopbackStation(OtherStation) { Title = "Other Band - Song Two" };
        var firstItem = Station("Akina FM", first.Url);
        var secondItem = Station("Harbor Jazz", second.Url, tags: "Jazz");

        await InRadioAsync([firstItem, secondItem], app =>
        {
            app.Vm.PlayRadioStation(firstItem);
            app.Until(() => app.Sink.Count > Rate / 4 && app.Shows("Night Drive"), "the first station");

            app.Vm.PlayRadioStation(secondItem);
            app.Until(() => app.Sink.SinceFlush().Count > Rate / 4 && app.Shows("Song Two"), "the second station");

            // Only the second station's sound since the change, and the first one's connection is closed.
            var heard = app.Sink.SinceFlush();
            Assert.Equal(CountingSound.AsHeard(OtherStation, heard.Count), heard);
            app.Until(() => first.Open == 0, "the first station's connection to close");
            Assert.Equal(1, second.Open);

            // What the first station plays next is of no interest to the display.
            first.Title = "The Band - A Late Song";
            app.For(500);
            Assert.False(app.Shows("A Late Song"), "a title of the station that was left is on the display");
            Assert.True(app.Shows("Song Two"), "the second station's title is gone from the display");
        });
    }

    /// <summary>
    /// An Ogg station starts a new stream inside its stream at each track. The sound must go
    /// on across that, and the title and the picture are in the headers there. Real files,
    /// made by the real ffmpeg program, with a real picture in the first one.
    /// </summary>
    [SkippableFact]
    public async Task An_Ogg_station_plays_on_across_its_tracks_and_the_display_shows_each_title_and_picture()
    {
        NeedsFfmpeg();
        var picture = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
        byte[] Number(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
        byte[] block = [.. Number(3), .. Number(9), .. "image/png"u8, .. Number(0), .. Number(1), .. Number(1), .. Number(32), .. Number(0), .. Number(picture.Length), .. picture];

        var one = Path.Combine(_session.Root, "one.ogg");
        var two = Path.Combine(_session.Root, "two.ogg");
        OggMaker.Make(one, seconds: 5, hertz: 440, "Night Drive", "The Band", Convert.ToBase64String(block));
        OggMaker.Make(two, seconds: 5, hertz: 880, "Song Two", "Other Band");

        using var station = new LoopbackOggStation(File.ReadAllBytes(one), File.ReadAllBytes(two));
        var item = Station("Akina FM", station.Url);

        await InRadioAsync([item], app =>
        {
            app.Vm.PlayRadioStation(item);
            app.Until(() => app.Sink.Count > 44100 && app.Shows("Night Drive") && app.Vm.CurrentAlbumArt is not null, "the first track, its title and its picture");
            Assert.True(app.Shows("The Band"), "the display does not show the first artist");

            station.NextTrack();
            app.Until(() => app.Shows("Song Two") && app.Vm.CurrentAlbumArt is null, "the second title, and the first picture gone");
            Assert.True(app.Shows("Other Band"), "the display does not show the second artist");

            // The second track is heard: more sound than the first one has, and its pitch.
            app.Until(() => app.Sink.Count > 44100 * 8, "sound of the second track", seconds: 20);
            var heard = app.Sink.Everything();
            Assert.InRange(Pitch(heard, 44100 * 2), 430, 450);
            Assert.InRange(Pitch(heard, 44100 * 7), 870, 890);
        });
    }

    /// <summary>The pitch of the half second of sound from <paramref name="first"/> on, in hertz: how often it goes from below zero to above.</summary>
    private static int Pitch(List<int> samples, int first)
    {
        var rises = 0;
        for (var i = first; i < first + 22050; i++)
        {
            if (samples[i] < 0 && samples[i + 1] >= 0)
            {
                rises++;
            }
        }
        return rises * 2;
    }

    /// <summary>
    /// The title comes in between the click on another station and the moment the window
    /// acts on it: the window finds both waiting, the change first.
    /// </summary>
    [SkippableFact]
    public async Task A_title_that_arrives_while_the_window_changes_stations_is_never_shown()
    {
        NeedsFfmpeg();
        using var first = new LoopbackStation { Title = "The Band - Night Drive" };
        using var second = new LoopbackStation(OtherStation) { Title = "Other Band - Song Two" };
        var firstItem = Station("Akina FM", first.Url);
        var secondItem = Station("Harbor Jazz", second.Url, tags: "Jazz");

        await InRadioAsync([firstItem, secondItem], app =>
        {
            app.Vm.PlayRadioStation(firstItem);
            app.Until(() => app.Sink.Count > Rate / 4 && app.Shows("Night Drive"), "the first station");

            var lines = new List<string>();
            app.Vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(app.Vm.CurrentTrackLine1))
                {
                    lines.Add(app.Vm.CurrentTrackLine1);
                }
            };

            // No work is done in the window here: the change of station waits for its turn
            // (a click is held for 120 ms), and then the late title waits behind it.
            app.Vm.PlayRadioStation(secondItem);
            Thread.Sleep(500);
            first.Title = "The Band - A Late Song";
            Thread.Sleep(1000);

            app.Until(() => app.Shows("Song Two"), "the second station's title");
            Assert.DoesNotContain("A Late Song", lines);
        });
    }

    [SkippableFact]
    public async Task A_file_takes_the_place_of_a_station_and_plays_to_its_own_end()
    {
        NeedsFfmpeg();
        using var station = new LoopbackStation(OtherStation) { Title = "The Band - Night Drive" };
        var item = Station("Akina FM", station.Url);
        var track = CountingSound.Track(Path.Combine(_session.Root, "library", "Dawn Patrol.wav"), "Dawn Patrol", seconds: 1.5);

        await InRadioAsync([item, track], app =>
        {
            app.Vm.PlayRadioStation(item);
            app.Until(() => app.Sink.Count > Rate / 4, "the station");

            // The person goes to Music while the station plays, and picks the file there.
            app.Vm.SelectedSidebarItem = app.Vm.LibraryItems.First(view => view.ViewConfigKey == "Music");
            app.Until(() => app.Vm.DisplayedItems is [var only] && only == track, "the Music view");
            app.Vm.PlayMusicItem(track);
            app.Until(() => app.Status == "Finished", "the end of the file");

            // The station, then the whole file and nothing after it: the station's end was
            // not taken for the file's, and no sound of the station came after the change.
            var heard = app.Sink.Everything();
            var ofStation = heard.TakeWhile(sample => sample >= CountingSound.AsHeard(OtherStation)).Count();
            Assert.True(ofStation > 0, "the station was not heard");
            Assert.Equal(CountingSound.AsHeard(0, Rate * 3 / 2), heard[ofStation..]);
            Assert.Equal(0, station.Open);
        });
    }

    [SkippableFact]
    public async Task A_station_that_sends_something_that_is_not_sound_is_told_in_the_status_line_and_its_connection_is_closed()
    {
        NeedsFfmpeg();
        using var station = new LoopbackStation { NotSound = true };
        var item = Station("Akina FM", station.Url);

        await InRadioAsync([item], app =>
        {
            app.Vm.PlayRadioStation(item);
            app.Until(() => app.Status == "Couldn't play this — the media source couldn't be opened." && station.Open == 0, "the message, and the connection closed", seconds: 40);

            Assert.Equal(1, station.Connections);
            Assert.Equal(0, app.Sink.Count);
            Assert.False(app.Vm.IsPlaybackLoading);
        });
    }

    [SkippableFact]
    public async Task A_station_that_cannot_be_reached_is_told_in_the_status_line()
    {
        NeedsFfmpeg();

        // A port that nothing listens on.
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var item = Station("Akina FM", $"http://127.0.0.1:{port}/live");

        await InRadioAsync([item], app =>
        {
            app.Vm.PlayRadioStation(item);
            app.Until(() => !app.Vm.IsPlaybackLoading && app.Status.StartsWith("Station unreachable", StringComparison.Ordinal), "the message", seconds: 30);

            Assert.Equal(0, app.Sink.Count);
        });
    }
}
