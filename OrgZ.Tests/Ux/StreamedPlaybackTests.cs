// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Tests.Ux;

/// <summary>
/// Sound that comes from a web address, in the real main window: a podcast episode that is
/// streamed, and a track of another computer's shared library. The web server is on this
/// computer; the app fetches from it with the real ffmpeg program.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class StreamedPlaybackTests : IDisposable
{
    private const int Rate = CountingSound.Rate;

    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    private static void NeedsFfmpeg() => Skip.IfNot(FfmpegSource.IsAvailable, "No ffmpeg program on this system: not in the tools folder of the test host and not on the path.");

    private static PodcastFeed Feed() => new() { Id = 7001, Title = "The Long Way Round", FeedUrl = "https://example.invalid/feed.xml" };

    private static PodcastEpisode Episode(string url, int durationSec = 0, long id = 9001)
        => new() { Id = id, Title = "Episode Nine", EnclosureUrl = url, EnclosureType = "audio/wav", DurationSec = durationSec, FeedId = 7001 };

    private Task InWindowAsync(Action<PlaybackWindow> body) => PlaybackWindow.RunAsync(_session, [], "Music", body);

    // ── A podcast episode ─────────────────────────────────────

    [SkippableFact]
    public async Task A_streamed_episode_is_heard_from_its_start_and_the_display_shows_it()
    {
        NeedsFfmpeg();
        using var site = new LoopbackMediaSite(CountingSound.Wav(seconds: 3), "audio/wav");
        var feed = Feed();
        var episode = Episode(site.Url("/file"));

        await InWindowAsync(app =>
        {
            app.Vm.PlayPodcastEpisode(feed, episode);
            app.Until(() => app.Sink.Count > Rate / 2, "sound");

            var heard = app.Sink.Everything();
            Assert.Equal(CountingSound.AsHeard(0, heard.Count), heard);

            Assert.True(app.Shows("Episode Nine"), "the display does not show the episode");
            Assert.True(app.Shows("The Long Way Round"), "the display does not show the podcast");
            Assert.Equal("Playing", app.Status);
            Assert.True(app.Vm.IsSeekEnabled);
            Assert.All(site.Requests(), request => Assert.StartsWith("Mozilla/5.0 ", request.UserAgent));
        });
    }

    [SkippableFact]
    public async Task An_episode_does_not_keep_the_volume_and_the_equalizer_of_the_track_before_it()
    {
        NeedsFfmpeg();
        using var site = new LoopbackMediaSite(CountingSound.Wav(seconds: 5, first: 1_000_000), "audio/wav");
        var feed = Feed();
        var episode = Episode(site.Url("/file"));
        var shaped = CountingSound.Track(Path.Combine(_session.Root, "library", "Dawn Patrol.wav"), "Dawn Patrol", seconds: 5, first: 4000);
        shaped.VolumeAdjustment = -50;
        shaped.EqPreset = "Rock";

        await PlaybackWindow.RunAsync(_session, [shaped], "Music", app =>
        {
            app.Vm.PlayMusicItem(shaped);
            app.Until(() => app.Sink.Count > Rate / 4, "sound of the track");

            app.Vm.PlayPodcastEpisode(feed, episode);
            app.Until(() => app.Shows("Episode Nine") && app.Sink.SinceFlush().Count > Rate / 4, "sound of the episode");

            var heard = app.Sink.SinceFlush();
            Assert.Equal(CountingSound.AsHeard(1_000_000, heard.Count), heard);
        });
    }

    [SkippableFact]
    public async Task The_length_the_decoder_measures_replaces_the_length_the_feed_gave()
    {
        NeedsFfmpeg();
        using var site = new LoopbackMediaSite(CountingSound.Wav(seconds: 3), "audio/wav");
        var feed = Feed();
        var episode = Episode(site.Url("/file"), durationSec: 754);

        await InWindowAsync(app =>
        {
            app.Vm.PlayPodcastEpisode(feed, episode);
            app.Until(() => app.Sink.Count > 0 && app.Vm.CurrentTrackDurationNumber == 3000, "the measured length on the display");

            Assert.Equal("0:03", app.Vm.CurrentTrackDuration);
        });
    }

    [SkippableFact]
    public async Task An_episode_behind_a_chain_of_redirects_longer_than_the_decoder_follows_plays()
    {
        NeedsFfmpeg();
        using var site = new LoopbackMediaSite(CountingSound.Wav(seconds: 3), "audio/wav");
        var feed = Feed();
        var episode = Episode(site.Url("/hop/12"));

        await InWindowAsync(app =>
        {
            app.Vm.PlayPodcastEpisode(feed, episode);
            app.Until(() => app.Sink.Count > Rate / 2, "sound", seconds: 30);

            var heard = app.Sink.Everything();
            Assert.Equal(CountingSound.AsHeard(0, heard.Count), heard);
        });
    }

    [SkippableFact]
    public async Task An_episode_goes_on_where_the_listener_left_it()
    {
        NeedsFfmpeg();
        using var site = new LoopbackMediaSite(CountingSound.Wav(seconds: 16), "audio/wav");
        var feed = Feed();
        var episode = Episode(site.Url("/file"));
        OrgZ.Services.Podcast.PodcastCache.RecordPlay(feed, episode);
        OrgZ.Services.Podcast.PodcastCache.UpdateListenPosition(episode.Id, 12_500, completed: false);

        await InWindowAsync(app =>
        {
            app.Vm.PlayPodcastEpisode(feed, episode);
            app.Until(() => app.Sink.Count > Rate / 4, "sound");

            var heard = app.Sink.Everything();
            Assert.Equal(CountingSound.AsHeard(Rate * 25 / 2, heard.Count), heard);
        });
    }

    [SkippableFact]
    public async Task The_place_in_an_episode_is_kept_while_it_plays()
    {
        NeedsFfmpeg();
        using var site = new LoopbackMediaSite(CountingSound.Wav(seconds: 30), "audio/wav");
        var feed = Feed();
        var episode = Episode(site.Url("/file"));

        await InWindowAsync(app =>
        {
            app.Vm.PlayPodcastEpisode(feed, episode);
            app.Until(() => OrgZ.Services.Podcast.PodcastCache.GetListenPosition(episode.Id) is { PositionMs: >= 5000 }, "the place to be kept", seconds: 20);

            var kept = OrgZ.Services.Podcast.PodcastCache.GetListenPosition(episode.Id)!.Value;
            Assert.False(kept.Completed);
            Assert.InRange(kept.PositionMs, 5000, 9000);
        });
    }

    [SkippableFact]
    public async Task A_downloaded_episode_plays_from_its_file_and_asks_no_server()
    {
        NeedsFfmpeg();
        using var site = new LoopbackMediaSite(CountingSound.Wav(seconds: 3, first: 500_000), "audio/wav");
        var feed = Feed();
        var episode = Episode(site.Url("/file"));
        var local = Path.Combine(_session.Root, "library", "episode-nine.wav");
        File.WriteAllBytes(local, CountingSound.Wav(seconds: 3));

        await InWindowAsync(app =>
        {
            app.Vm.PlayPodcastEpisode(feed, episode, local);
            app.Until(() => app.Sink.Count > Rate / 2, "sound");

            var heard = app.Sink.Everything();
            Assert.Equal(CountingSound.AsHeard(0, heard.Count), heard);
            Assert.Empty(site.Requests());
        });
    }

    [SkippableFact]
    public async Task An_episode_that_the_server_does_not_have_is_told_in_the_status_line()
    {
        NeedsFfmpeg();
        using var site = new LoopbackMediaSite(CountingSound.Wav(seconds: 1), "audio/wav");
        var feed = Feed();
        var episode = Episode(site.Url("/gone"));

        await InWindowAsync(app =>
        {
            app.Vm.PlayPodcastEpisode(feed, episode);
            app.Until(() => app.Status == "Couldn't play this — the media source couldn't be opened.", "the message", seconds: 30);

            Assert.Equal(0, app.Sink.Count);
            Assert.False(app.Vm.IsPlaybackLoading);
        });
    }

    // ── A track of a shared library ───────────────────────────

    [SkippableFact]
    public async Task The_tracks_of_a_shared_library_follow_each_other_with_no_gap()
    {
        NeedsFfmpeg();
        using var one = new LoopbackMediaSite(CountingSound.Wav(seconds: 1), "audio/wav");
        using var two = new LoopbackMediaSite(CountingSound.Wav(seconds: 1, first: 1_000_000), "audio/wav");
        static MediaItem Shared(LoopbackMediaSite site, string title) => new()
        {
            Id = $"share:127.0.0.1:{site.Port}:t1",
            Kind = MediaKind.Music,
            Source = $"share:127.0.0.1:{site.Port}",
            Title = title,
            Artist = "Night Drive",
            Album = "Akina Pass",
            StreamUrl = site.Url("/file"),
            Duration = TimeSpan.FromSeconds(1),
        };
        var first = Shared(one, "Downhill");
        var second = Shared(two, "Uphill");

        await PlaybackWindow.RunAsync(_session, [first, second], "Music", app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Count > 0, "the first sound");
            app.Vm.PlayNext(second);
            app.Until(() => app.Shows("Uphill"), "the second title");
            Assert.False(app.Vm.IsPlaybackLoading);
            app.Until(() => app.Status == "Finished", "the end of the list");

            Assert.Equal([.. CountingSound.AsHeard(0, Rate), .. CountingSound.AsHeard(1_000_000, Rate)], app.Sink.Everything());
            Assert.Equal(1, app.Sink.Drains);
        });
    }

    [SkippableFact]
    public async Task A_track_of_a_shared_library_is_fetched_from_its_host_and_goes_to_a_place_by_asking_for_a_part()
    {
        NeedsFfmpeg();
        using var site = new LoopbackMediaSite(CountingSound.Wav(seconds: 20), "audio/wav");
        var track = new MediaItem
        {
            Id = $"share:127.0.0.1:{site.Port}:t1",
            Kind = MediaKind.Music,
            Source = $"share:127.0.0.1:{site.Port}",
            Title = "Downhill",
            Artist = "Night Drive",
            Album = "Akina Pass",
            StreamUrl = site.Url("/file"),
            Duration = TimeSpan.FromSeconds(20),
        };

        await PlaybackWindow.RunAsync(_session, [track], "Music", app =>
        {
            app.Vm.PlayMusicItem(track);
            app.Until(() => app.Sink.Count > Rate / 2, "sound");

            var heard = app.Sink.Everything();
            Assert.Equal(CountingSound.AsHeard(0, heard.Count), heard);
            Assert.True(app.Shows("Downhill"), "the display does not show the title");
            Assert.True(app.Shows("Night Drive — Akina Pass"), "the display does not show the artist and the album");

            app.Vm.CurrentTrackTimeNumberPointerPressed();
            app.Vm.CurrentTrackTimeNumber = 15_000;
            app.Vm.CurrentTrackTimeNumberPointerReleased();
            app.Until(() => app.Sink.SinceFlush().Count > Rate / 4, "sound after the seek");

            var after = app.Sink.SinceFlush();
            Assert.Equal(CountingSound.AsHeard(Rate * 15, after.Count), after);
            Assert.Contains(site.Requests(), request => request.Path == "/file" && request.Range is { } range && !range.StartsWith("bytes=0-", StringComparison.Ordinal));
        });
    }
}
