// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Threading;

namespace OrgZ.Tests.Ux;

/// <summary>
/// Playing files in the real main window: the app's view model, engine and audio bus, the
/// real ffmpeg program, and real files on the disk. The one stand-in is the output device,
/// which keeps what it is given. Each file holds sound that counts its own frames, so a test
/// can say which frames of which file were heard, and in which order.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class PlaybackTests : IDisposable
{
    private const int Rate = CountingSound.Rate;

    // Where the frames of the second and the third file start, so no two files share a number.
    private const int SecondFile = 1_000_000;
    private const int ThirdFile = 2_000_000;

    private const string CannotPlay = "Couldn't play this — the media source couldn't be opened.";

    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    private static void NeedsFfmpeg() => Skip.IfNot(FfmpegSource.IsAvailable, "No ffmpeg program on this system: not in the tools folder of the test host and not on the path.");

    /// <summary>
    /// A track of one album. Its number follows from where its frames start, and the list
    /// shows the tracks of a test in the order of their numbers.
    /// </summary>
    private MediaItem Track(string title, double seconds, int first = 0)
        => CountingSound.Track(Path.Combine(_session.Root, "library", title + ".wav"), title, seconds, first, number: (uint)(first / SecondFile) + 1);

    private Task InMusicAsync(IReadOnlyList<MediaItem> items, Action<PlaybackWindow> body) => PlaybackWindow.RunAsync(_session, items, "Music", body);

    // ── A track, from its first frame to the display ──────────

    [SkippableFact]
    public async Task A_track_is_heard_from_its_first_frame_and_the_display_shows_it()
    {
        NeedsFfmpeg();
        var track = Track("Dawn Patrol", seconds: 3);

        await InMusicAsync([track], app =>
        {
            app.Vm.PlayMusicItem(track);
            app.Until(() => app.Sink.Count >= Rate / 2, "half a second of sound");

            var heard = app.Sink.Everything();
            Assert.Equal(CountingSound.AsHeard(0, heard.Count), heard);

            Assert.True(app.Shows("Dawn Patrol"), "the display does not show the title");
            Assert.True(app.Shows("Fox Council — First Light"), "the display does not show the artist and the album");
            Assert.Equal("Playing", app.Status);
            Assert.Equal(3000, app.Vm.CurrentTrackDurationNumber);
            Assert.Equal("0:03", app.Vm.CurrentTrackDuration);
            Assert.True(app.Vm.IsSeekEnabled);
            Assert.False(app.Vm.IsPlaybackLoading);
        });
    }

    [SkippableFact]
    public async Task The_position_on_the_display_follows_the_sound()
    {
        NeedsFfmpeg();
        var track = Track("Dawn Patrol", seconds: 4);

        await InMusicAsync([track], app =>
        {
            app.Vm.PlayMusicItem(track);
            app.Until(() => app.Sink.Count >= Rate * 3 / 2, "a second and a half of sound");

            // The position is told four times a second, so it is no further behind than that
            // and the time one buffer takes.
            var heardMs = app.Sink.Count * 1000L / Rate;
            app.For(50);
            Assert.InRange(app.Vm.CurrentTrackTimeNumber, heardMs - 600, heardMs + 400);
        });
    }

    [SkippableFact]
    public async Task The_length_the_decoder_measures_replaces_a_wrong_length_in_the_library()
    {
        NeedsFfmpeg();
        var track = Track("Dawn Patrol", seconds: 2);
        track.Duration = TimeSpan.FromSeconds(95);   // what a stale library row says

        await InMusicAsync([track], app =>
        {
            app.Vm.PlayMusicItem(track);
            app.Until(() => app.Sink.Count > 0 && app.Vm.CurrentTrackDurationNumber == 2000, "the measured length on the display");

            Assert.Equal("0:02", app.Vm.CurrentTrackDuration);
        });
    }

    // ── The end of a track ────────────────────────────────────

    [SkippableFact]
    public async Task At_the_end_of_a_track_the_next_one_plays_and_after_the_last_one_playback_is_finished()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 0.6);
        var second = Track("Glass Harbor", seconds: 0.6, first: SecondFile);

        await InMusicAsync([first, second], app =>
        {
            Assert.Equal([first, second], app.Vm.DisplayedItems);

            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Count > 0, "the first sound");
            var flushes = app.Sink.Flushes;
            app.Until(() => app.Shows("Glass Harbor"), "the second title");
            Assert.True(second.IsPlaying);
            Assert.False(first.IsPlaying);
            Assert.Same(second, app.Vm.SelectedItem);
            Assert.Equal("Playing", app.Status);
            Assert.Equal(600, app.Vm.CurrentTrackDurationNumber);
            Assert.InRange(app.Vm.CurrentTrackTimeNumber, 0, 600);
            Assert.False(app.Vm.IsNextTrackButtonEnabled);
            Assert.True(app.Vm.IsBackTrackButtonEnabled);

            // The outputs went on from one to the other: not emptied, not waited for.
            Assert.Equal((flushes, 0), (app.Sink.Flushes, app.Sink.Drains));

            app.Until(() => app.Status == "Finished", "the end of the list");

            // Each frame of the first file, then each frame of the second: none lost at the
            // end of a file, none twice, nothing in between.
            var frames = (int)(Rate * 0.6);
            Assert.Equal([.. CountingSound.AsHeard(0, frames), .. CountingSound.AsHeard(SecondFile, frames)], app.Sink.Everything());
            Assert.Equal(1, app.Sink.Drains);
            Assert.Equal((1, 1), (first.PlayCount, second.PlayCount));

            Assert.False(app.Shows("Glass Harbor"), "the display still shows the last track");
            Assert.Equal(0, app.Vm.CurrentTrackDurationNumber);
        });
    }

    [SkippableFact]
    public async Task When_every_track_that_is_left_is_unticked_the_end_of_a_track_ends_playback()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 0.5);
        var second = Track("Glass Harbor", seconds: 0.5, first: SecondFile);
        second.IsChecked = false;

        await InMusicAsync([first, second], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Status == "Finished", "the end of the track");

            Assert.Equal(CountingSound.AsHeard(0, Rate / 2), app.Sink.Everything());
            Assert.False(second.IsPlaying);
        });
    }

    [SkippableFact]
    public async Task Next_does_nothing_when_every_track_that_is_left_is_unticked()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 5);
        var second = Track("Glass Harbor", seconds: 5, first: SecondFile);
        second.IsChecked = false;

        await InMusicAsync([first, second], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Count > Rate / 4, "sound of the first track");

            app.Vm.ButtonNextTrack();
            app.For(400);

            Assert.True(app.Shows("Dawn Patrol"), "the display does not show the track that plays");
            Assert.True(first.IsPlaying);
            Assert.False(second.IsPlaying);
            var heard = app.Sink.SinceFlush();
            Assert.Equal(CountingSound.AsHeard(0, heard.Count), heard);
            Assert.True(heard.Count > Rate / 2, "the first track did not play on");
        });
    }

    [SkippableFact]
    public async Task With_auto_advance_off_the_end_of_a_track_ends_playback()
    {
        NeedsFfmpeg();
        Settings.Set("OrgZ.AutoAdvance", false);
        var first = Track("Dawn Patrol", seconds: 0.5);
        var second = Track("Glass Harbor", seconds: 0.5, first: SecondFile);

        await InMusicAsync([first, second], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Status == "Finished", "the end of the track");
            app.For(300);

            Assert.Equal(CountingSound.AsHeard(0, Rate / 2), app.Sink.Everything());
        });
    }

    [SkippableFact]
    public async Task The_end_of_a_track_that_was_replaced_does_not_move_the_new_track_on()
    {
        NeedsFfmpeg();
        var picked = Track("Dawn Patrol", seconds: 5);
        var last = Track("Glass Harbor", seconds: 0.4, first: SecondFile);

        await InMusicAsync([picked, last], app =>
        {
            app.Vm.PlayMusicItem(last);
            app.Until(() => app.Sink.Count > 0, "the first sound");

            // The person picks the other track while the last of the list is in its last
            // moments. The window is busy (nothing is handled here), the last track ends
            // meanwhile, and then the window handles both: the pick first, then the end that
            // came after it.
            app.Vm.PlayMusicItem(picked);
            Thread.Sleep(900);
            Assert.Equal((int)(Rate * 0.4), app.Sink.Count);

            app.Until(() => app.Sink.SinceFlush().Count > Rate / 4, "sound of the track that was picked");
            app.For(300);

            Assert.True(app.Shows("Dawn Patrol"), "the display does not show the track that was picked");
            var heard = app.Sink.SinceFlush();
            Assert.Equal(CountingSound.AsHeard(0, heard.Count), heard);
        });
    }

    // ── From one track to the next with no gap ────────────────

    [SkippableFact]
    public async Task A_track_that_was_picked_stays_when_the_next_one_had_started_by_itself_before_the_pick_was_handled()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 0.5);
        var second = Track("Glass Harbor", seconds: 5, first: SecondFile);
        var third = Track("The Long Way Round", seconds: 5, first: ThirdFile);

        await InMusicAsync([first, second, third], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Count > 0, "the first sound");

            // The window is busy: the pick waits, the engine goes on to the second track,
            // and only then are both handled, the pick first.
            app.Vm.PlayMusicItem(third);
            Thread.Sleep(1200);
            Assert.Contains(CountingSound.AsHeard(SecondFile), app.Sink.Everything());

            app.Until(() => app.Sink.SinceFlush().Count > Rate / 4, "sound of the track that was picked");
            app.For(300);

            Assert.True(app.Shows("The Long Way Round"), "the display does not show the track that was picked");
            Assert.True(third.IsPlaying);
            Assert.Equal(0, second.PlayCount);
            var heard = app.Sink.SinceFlush();
            Assert.Equal(CountingSound.AsHeard(ThirdFile, heard.Count), heard);
        });
    }

    [SkippableFact]
    public async Task The_display_goes_to_the_next_track_when_the_outputs_have_played_out_the_last_one()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 0.5);
        var second = Track("Glass Harbor", seconds: 5, first: SecondFile);

        await InMusicAsync([first, second], app =>
        {
            app.Sink.Depth = TimeSpan.FromSeconds(1);
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Count > Rate, "half a second of the second track at the output");

            Assert.True(app.Shows("Dawn Patrol"), "the display went on while the first track was still heard");
            Assert.True(first.IsPlaying);

            app.Until(() => app.Shows("Glass Harbor"), "the second title");
            Assert.InRange(app.Sink.Count, Rate * 14 / 10, Rate * 20 / 10);
            app.Until(() => app.Vm.CurrentTrackTimeNumber >= 1000, "the position in the second track");
            Assert.True(app.Vm.CurrentTrackTimeNumber < 2000);
        });
    }

    [SkippableFact]
    public async Task What_is_put_next_in_the_queue_while_a_track_plays_is_what_follows_it()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 1.5);
        var second = Track("Glass Harbor", seconds: 0.5, first: SecondFile);
        var third = Track("The Long Way Round", seconds: 0.5, first: ThirdFile);

        await InMusicAsync([first, second], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Count > Rate / 2, "half a second of sound");

            app.Vm.PlayNext(third);
            app.Until(() => app.Status == "Finished", "the end of the list");

            Assert.Equal([.. CountingSound.AsHeard(0, Rate * 3 / 2), .. CountingSound.AsHeard(ThirdFile, Rate / 2), .. CountingSound.AsHeard(SecondFile, Rate / 2)], app.Sink.Everything());
            Assert.Equal(1, app.Sink.Drains);
        });
    }

    [SkippableFact]
    public async Task Auto_advance_turned_off_while_a_track_plays_ends_playback_at_its_end()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 1.5);
        var second = Track("Glass Harbor", seconds: 5, first: SecondFile);

        await InMusicAsync([first, second], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Count > Rate / 2, "half a second of sound");

            Settings.Set("OrgZ.AutoAdvance", false);
            app.Until(() => app.Status == "Finished", "the end of the track");
            app.For(300);

            Assert.Equal(CountingSound.AsHeard(0, Rate * 3 / 2), app.Sink.Everything());
        });
    }

    [SkippableFact]
    public async Task When_the_queue_changes_after_the_engine_has_gone_on_the_queue_as_it_is_now_decides()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 0.5);
        var second = Track("Glass Harbor", seconds: 5, first: SecondFile);
        var third = Track("The Long Way Round", seconds: 5, first: ThirdFile);

        await InMusicAsync([first, second, third], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Count > 0, "the first sound");

            // The window is busy until the second track is at the output. Then, before the
            // window has handled that, the person takes it out of the queue.
            Thread.Sleep(1200);
            Assert.Contains(CountingSound.AsHeard(SecondFile), app.Sink.Everything());
            app.Vm.RemoveFromQueue(0);

            app.Until(() => app.Shows("The Long Way Round") && app.Sink.SinceFlush().Count > Rate / 4, "sound of the track that follows now");
            Assert.True(third.IsPlaying);
            Assert.Equal(0, second.PlayCount);
            var heard = app.Sink.SinceFlush();
            Assert.Equal(CountingSound.AsHeard(ThirdFile, heard.Count), heard);
        });
    }

    [SkippableFact]
    public async Task A_stop_that_comes_with_the_join_stays_and_play_starts_the_track_that_is_shown()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 0.5);
        var second = Track("Glass Harbor", seconds: 5, first: SecondFile);

        await InMusicAsync([first, second], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Count > 0, "the first sound");

            // The window is busy: the stop waits, the engine goes on to the second track,
            // and then the window handles the stop before it hears of that.
            app.Vm.Stop();
            Thread.Sleep(1200);
            Assert.Contains(CountingSound.AsHeard(SecondFile), app.Sink.Everything());
            app.For(400);

            Assert.Equal("Stopped", app.Status);
            Assert.True(app.Shows("Dawn Patrol"), "the display went on although playback was stopped");
            Assert.True(first.IsPlaying);
            Assert.Equal(0, second.PlayCount);

            app.Vm.Play();
            app.Until(() => app.Sink.SinceFlush().Count > Rate / 4, "sound after play");
            var heard = app.Sink.SinceFlush();
            Assert.Equal(CountingSound.AsHeard(0, Rate / 4), heard[..(Rate / 4)]);
        });
    }

    [SkippableFact]
    public async Task The_next_track_has_its_own_volume_from_its_first_frame_even_when_the_window_is_busy_all_the_time()
    {
        NeedsFfmpeg();
        var plain = Track("Dawn Patrol", seconds: 0.5);
        var quiet = Track("Glass Harbor", seconds: 5, first: SecondFile);
        quiet.VolumeAdjustment = -50;

        await InMusicAsync([plain, quiet], app =>
        {
            // The window starts the track and does nothing after that: it handles no report
            // of the position, so what it said at the start is all the engine knows.
            app.Vm.PlayMusicItem(plain);
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1800);

            var heard = app.Sink.Everything();
            Assert.True(heard.Count > Rate * 3 / 4, "the second track has not started");
            Assert.Equal(CountingSound.AsHeard(0, Rate / 2), heard[..(Rate / 2)]);
            for (var frame = 0; frame < heard.Count - (Rate / 2); frame++)
            {
                var half = CountingSound.AsHeard(SecondFile + frame) / 2;
                Assert.InRange(heard[(Rate / 2) + frame], half - 20, half + 20);
            }
        });
    }

    [SkippableFact]
    public async Task With_the_title_of_the_next_track_come_its_own_time_and_length()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 0.8);
        var second = Track("Glass Harbor", seconds: 2, first: SecondFile);
        second.Duration = null;   // not known until the decoder has measured it

        await InMusicAsync([first, second], app =>
        {
            (long Time, long Length, string Text)? shown = null;
            app.Vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(app.Vm.CurrentTrackLine1) && app.Vm.CurrentTrackLine1 == "Glass Harbor")
                {
                    shown = (app.Vm.CurrentTrackTimeNumber, app.Vm.CurrentTrackDurationNumber, app.Vm.CurrentTrackTime);
                }
            };

            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Vm.CurrentTrackTimeNumber >= 500, "the position in the first track");
            app.Until(() => shown is not null, "the second title");
            Assert.Equal((0, 0, "0:00"), shown);

            app.Until(() => app.Vm.CurrentTrackDurationNumber == 2000, "the measured length");
        });
    }

    /// <summary>The button asks for the pause in a later turn of the window than <c>Pause</c> does: one comes after the news of the join, the other before it.</summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pause_that_comes_with_the_join_stays_and_the_display_shows_the_track_that_is_paused(bool withTheButton)
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 0.5);
        var second = Track("Glass Harbor", seconds: 2, first: SecondFile);

        await InMusicAsync([first, second], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Count > 0, "the first sound");

            // The pause waits while the window is busy, and the engine goes on meanwhile.
            if (withTheButton)
            {
                app.Vm.ButtonPlayPause();
            }
            else
            {
                app.Vm.Pause();
            }
            Thread.Sleep(1200);
            Assert.Contains(CountingSound.AsHeard(SecondFile), app.Sink.Everything());
            app.Until(() => app.Shows("Glass Harbor"), "the second title");
            app.For(300);

            Assert.Equal("Paused", app.Status);
            var held = app.Sink.Count;
            app.For(400);
            Assert.Equal(held, app.Sink.Count);

            app.Vm.ButtonPlayPause();
            app.Until(() => app.Status == "Finished", "the end of the list");
            Assert.Equal([.. CountingSound.AsHeard(0, Rate / 2), .. CountingSound.AsHeard(SecondFile, Rate * 2)], app.Sink.Everything());
        });
    }

    [SkippableFact]
    public async Task With_repeat_one_the_track_follows_itself_with_no_gap()
    {
        NeedsFfmpeg();
        var track = Track("Dawn Patrol", seconds: 0.5);
        var other = Track("Glass Harbor", seconds: 5, first: SecondFile);

        await InMusicAsync([track, other], app =>
        {
            app.Vm.RepeatMode = RepeatMode.One;
            app.Vm.PlayMusicItem(track);
            app.Until(() => track.PlayCount == 3, "the third time");
            app.Vm.Stop();
            app.Until(() => app.Status == "Stopped", "the stop");

            var heard = app.Sink.Everything();
            Assert.True(heard.Count > Rate);
            Assert.Equal([.. Enumerable.Range(0, heard.Count).Select(frame => CountingSound.AsHeard(frame % (Rate / 2)))], heard);
            Assert.Equal(0, app.Sink.Drains);
        });
    }

    [SkippableFact]
    public async Task A_next_track_with_a_start_time_starts_there()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 0.5);
        var second = Track("Glass Harbor", seconds: 3, first: SecondFile);
        second.UseStartTime = true;
        second.StartTime = TimeSpan.FromSeconds(2.5);

        await InMusicAsync([first, second], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Status == "Finished", "the end of the list");

            Assert.Equal([.. CountingSound.AsHeard(0, Rate / 2), .. CountingSound.AsHeard(SecondFile + (Rate * 5 / 2), Rate / 2)], app.Sink.Everything());
            Assert.Equal(1, app.Sink.Drains);
        });
    }

    [SkippableFact]
    public async Task A_next_track_whose_file_is_gone_is_told_when_the_one_that_plays_has_ended()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 0.6);
        var gone = Track("Glass Harbor", seconds: 1, first: SecondFile);
        File.Delete(gone.FilePath!);

        await InMusicAsync([first, gone], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Status == CannotPlay, "the message");

            Assert.Equal(CountingSound.AsHeard(0, (int)(Rate * 0.6)), app.Sink.Everything());
            Assert.True(app.Shows("Glass Harbor"), "the display does not show which track cannot be played");
        });
    }

    [SkippableFact]
    public async Task The_chapters_of_a_book_follow_each_other_and_a_finished_one_starts_from_its_top_next_time()
    {
        NeedsFfmpeg();
        var first = Track("Chapter One", seconds: 0.5);
        var second = Track("Chapter Two", seconds: 0.5, first: SecondFile);
        first.Kind = MediaKind.Audiobook;
        second.Kind = MediaKind.Audiobook;
        first.LastPositionMs = 9_000;   // what is left of a listen: not a place to go back to

        await InMusicAsync([first, second], app =>
        {
            app.Vm.PlayBook(new OwnedBook { BookFolder = Path.GetDirectoryName(first.FilePath)!, Title = "A Book", ChapterCount = 2, Chapters = [first, second] });
            app.Until(() => second.PlayCount == 1, "the second chapter");
            Assert.Equal(0, first.LastPositionMs);

            app.Until(() => app.Status == "Finished", "the end of the book");
            Assert.Equal([.. CountingSound.AsHeard(0, Rate / 2), .. CountingSound.AsHeard(SecondFile, Rate / 2)], app.Sink.Everything());
            Assert.Equal(1, app.Sink.Drains);
        });
    }

    [SkippableFact]
    public async Task A_book_on_repeat_starts_from_its_top_and_not_where_it_was_left()
    {
        NeedsFfmpeg();
        var book = Track("The Whole Book", seconds: 13);
        book.Kind = MediaKind.Audiobook;
        book.LastPositionMs = 12_000;

        await InMusicAsync([book], app =>
        {
            app.Vm.RepeatMode = RepeatMode.One;
            app.Vm.PlayMusicItem(book);
            app.Until(() => app.Vm.CurrentTrackTimeNumber > 12_000, "the first position that is shown, which saves the place");

            // The place is saved again and again as the book plays. At the end it is
            // cleared, but the engine is told before that what follows.
            book.LastPositionMs = 12_900;
            app.Until(() => app.Sink.Count > Rate * 3 / 2, "the book for the second time");

            var heard = app.Sink.Everything();
            Assert.Equal([.. CountingSound.AsHeard(Rate * 12, Rate), .. CountingSound.AsHeard(0, heard.Count - Rate)], heard);
        });
    }

    [SkippableFact]
    public async Task The_tracks_of_a_disc_follow_each_other_with_no_gap()
    {
        NeedsFfmpeg();
        var first = DiscTrack("Dawn Patrol", seconds: 1, first: 0);
        var second = DiscTrack("Glass Harbor", seconds: 0.5, first: SecondFile);

        await InMusicAsync([], app =>
        {
            app.Vm.CdTrackList.Add(first);
            app.Vm.CdTrackList.Add(second);
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Shows("Glass Harbor"), "the second title");
            Assert.True(second.IsPlaying);
            Assert.False(app.Vm.IsPlaybackLoading);
            app.Until(() => app.Status == "Finished", "the end of the disc");

            Assert.Equal([.. CountingSound.AsHeard(0, Rate), .. CountingSound.AsHeard(SecondFile, Rate / 2)], app.Sink.Everything());
            Assert.Equal(1, app.Sink.Drains);
        });
    }

    // ── Pause, stop, skip ─────────────────────────────────────

    [SkippableFact]
    public async Task The_play_button_pauses_and_goes_on_and_no_frame_is_lost_or_heard_twice()
    {
        NeedsFfmpeg();
        var track = Track("Dawn Patrol", seconds: 2);

        await InMusicAsync([track], app =>
        {
            app.Vm.PlayMusicItem(track);
            app.Until(() => app.Sink.Count >= Rate / 4, "a quarter of a second of sound");

            app.Vm.ButtonPlayPause();
            app.Until(() => app.Status == "Paused", "the pause");
            app.For(150);   // a buffer that was on its way lands
            var held = app.Sink.Count;
            app.For(500);
            Assert.Equal(held, app.Sink.Count);
            Assert.InRange(held, Rate / 4, Rate);

            app.Vm.ButtonPlayPause();
            app.Until(() => app.Status == "Finished", "the end of the track");

            Assert.Equal(CountingSound.AsHeard(0, Rate * 2), app.Sink.Everything());
        });
    }

    [SkippableFact]
    public async Task A_skip_while_paused_shows_the_next_track_and_plays_none_of_it_until_play_is_pressed()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 5);
        var second = Track("Glass Harbor", seconds: 5, first: SecondFile);

        await InMusicAsync([first, second], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Count > 0, "the first sound");
            app.Vm.ButtonPlayPause();
            app.Until(() => app.Status == "Paused", "the pause");

            // The window is busy right after the skip: a pause that waits for its turn would
            // come after the new track has been heard for most of a second.
            app.Vm.ButtonNextTrack();
            Thread.Sleep(700);
            app.For(200);

            Assert.True(app.Shows("Glass Harbor"), "the display does not show the track that was skipped to");
            Assert.Equal("Paused", app.Status);
            Assert.DoesNotContain(app.Sink.Everything(), sample => sample >= CountingSound.AsHeard(SecondFile));

            app.Vm.ButtonPlayPause();
            app.Until(() => app.Sink.SinceFlush().Count > Rate / 4, "sound of the second track");

            // From its first frame: nothing of it was played and thrown away while paused.
            var heard = app.Sink.SinceFlush();
            Assert.Equal(CountingSound.AsHeard(SecondFile, heard.Count), heard);
        });
    }

    [SkippableFact]
    public async Task After_a_stop_play_starts_the_track_again_from_its_first_frame()
    {
        NeedsFfmpeg();
        var track = Track("Dawn Patrol", seconds: 5);

        await InMusicAsync([track], app =>
        {
            app.Vm.PlayMusicItem(track);
            app.Until(() => app.Sink.Count >= Rate / 4, "a quarter of a second of sound");

            app.Vm.Stop();
            app.Until(() => app.Status == "Stopped", "the stop");
            var stoppedAt = app.Sink.Count;
            app.For(300);
            Assert.Equal(stoppedAt, app.Sink.Count);
            Assert.True(app.Shows("Dawn Patrol"), "a stop took the track off the display");

            app.Vm.Play();
            app.Until(() => app.Sink.SinceFlush().Count > Rate / 4, "sound after play");

            var heard = app.Sink.SinceFlush();
            Assert.Equal(CountingSound.AsHeard(0, heard.Count), heard);
            Assert.Equal(5000, app.Vm.CurrentTrackDurationNumber);
        });
    }

    [SkippableFact]
    public async Task Letting_go_of_the_seek_bar_goes_to_that_frame()
    {
        NeedsFfmpeg();
        var track = Track("Dawn Patrol", seconds: 10);

        await InMusicAsync([track], app =>
        {
            app.Vm.PlayMusicItem(track);
            app.Until(() => app.Sink.Count > 0, "the first sound");

            app.Vm.CurrentTrackTimeNumberPointerPressed();
            app.Vm.CurrentTrackTimeNumber = 6500;
            app.Vm.CurrentTrackTimeNumberPointerReleased();
            app.Until(() => app.Sink.SinceFlush().Count > Rate / 4, "sound after the seek");

            var heard = app.Sink.SinceFlush();
            Assert.Equal(CountingSound.AsHeard(Rate * 13 / 2, heard.Count), heard);
        });
    }

    // ── What Get Info sets for a track ────────────────────────

    [SkippableFact]
    public async Task A_track_with_a_start_time_starts_there()
    {
        NeedsFfmpeg();
        var track = Track("Dawn Patrol", seconds: 4);
        track.UseStartTime = true;
        track.StartTime = TimeSpan.FromSeconds(2.5);

        await InMusicAsync([track], app =>
        {
            app.Vm.PlayMusicItem(track);
            app.Until(() => app.Sink.Count > Rate / 4, "sound");

            var heard = app.Sink.Everything();
            Assert.Equal(CountingSound.AsHeard(Rate * 5 / 2, heard.Count), heard);
        });
    }

    [SkippableFact]
    public async Task A_track_with_a_stop_time_ends_there_and_the_next_one_plays()
    {
        NeedsFfmpeg();
        var first = Track("Dawn Patrol", seconds: 6);
        first.UseStopTime = true;
        first.StopTime = TimeSpan.FromSeconds(0.5);
        var second = Track("Glass Harbor", seconds: 5, first: SecondFile);

        await InMusicAsync([first, second], app =>
        {
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Everything().Any(sample => sample >= CountingSound.AsHeard(SecondFile)), "sound of the second track");

            // The stop is taken at the next report of the position after it: less than a
            // second and a half of a six-second track was heard.
            var ofFirst = app.Sink.Everything().Count(sample => sample < CountingSound.AsHeard(SecondFile));
            Assert.InRange(ofFirst, Rate / 2, Rate * 3 / 2);
            Assert.True(app.Shows("Glass Harbor"), "the display does not show the second track");
        });
    }

    [SkippableFact]
    public async Task An_audiobook_goes_on_where_the_listener_left_it()
    {
        NeedsFfmpeg();
        var chapter = Track("Chapter One", seconds: 14);
        chapter.Kind = MediaKind.Audiobook;
        chapter.LastPositionMs = 12_000;

        await PlaybackWindow.RunAsync(_session, [chapter], "Music", app =>
        {
            app.Vm.PlayMusicItem(chapter);
            app.Until(() => app.Sink.Count > Rate / 4, "sound");

            var heard = app.Sink.Everything();
            Assert.Equal(CountingSound.AsHeard(Rate * 12, heard.Count), heard);
        });
    }

    [SkippableFact]
    public async Task An_audiobook_left_in_its_first_seconds_starts_from_the_top()
    {
        NeedsFfmpeg();
        var chapter = Track("Chapter One", seconds: 14);
        chapter.Kind = MediaKind.Audiobook;
        chapter.LastPositionMs = 6_000;

        await PlaybackWindow.RunAsync(_session, [chapter], "Music", app =>
        {
            app.Vm.PlayMusicItem(chapter);
            app.Until(() => app.Sink.Count > Rate / 4, "sound");

            var heard = app.Sink.Everything();
            Assert.Equal(CountingSound.AsHeard(0, heard.Count), heard);
        });
    }

    [SkippableFact]
    public async Task A_track_with_a_volume_adjustment_is_heard_at_that_level_and_the_next_one_at_its_own()
    {
        NeedsFfmpeg();
        var quiet = Track("Dawn Patrol", seconds: 0.5, first: 4000);
        quiet.VolumeAdjustment = -50;
        var plain = Track("Glass Harbor", seconds: 0.5, first: SecondFile);

        await InMusicAsync([quiet, plain], app =>
        {
            app.Vm.PlayMusicItem(quiet);
            app.Until(() => app.Status == "Finished", "the end of the list");

            var heard = app.Sink.Everything();
            Assert.Equal(Rate, heard.Count);

            // Half the level for the first file (to the last bit but one), the file's own for the second.
            for (var frame = 0; frame < Rate / 2; frame++)
            {
                Assert.InRange(heard[frame], (CountingSound.AsHeard(4000 + frame) / 2) - 2, (CountingSound.AsHeard(4000 + frame) / 2) + 2);
            }
            Assert.Equal(CountingSound.AsHeard(SecondFile, Rate / 2), heard[(Rate / 2)..]);
        });
    }

    [SkippableFact]
    public async Task A_track_with_an_equalizer_preset_is_heard_through_it_and_the_next_one_is_not()
    {
        NeedsFfmpeg();
        var shaped = Track("Dawn Patrol", seconds: 0.5, first: 4000);
        shaped.EqPreset = "Rock";
        var plain = Track("Glass Harbor", seconds: 0.5, first: SecondFile);

        await InMusicAsync([shaped, plain], app =>
        {
            app.Vm.PlayMusicItem(shaped);
            app.Until(() => app.Status == "Finished", "the end of the list");

            var heard = app.Sink.Everything();
            Assert.Equal(Rate, heard.Count);
            Assert.NotEqual(CountingSound.AsHeard(4000, Rate / 2), heard[..(Rate / 2)]);
            Assert.Equal(CountingSound.AsHeard(SecondFile, Rate / 2), heard[(Rate / 2)..]);
        });
    }

    /// <summary>A track of a disc, on the path macOS uses: the disc's tracks are files there.</summary>
    private MediaItem DiscTrack(string title, double seconds, int first)
    {
        var file = Track(title, seconds, first);
        return new MediaItem
        {
            Id = "cd:test:" + title,
            Kind = MediaKind.Music,
            Source = "cdda",
            Title = title,
            Artist = file.Artist,
            Album = file.Album,
            Track = file.Track,
            StreamUrl = new Uri(file.FilePath!).AbsoluteUri,
            Duration = file.Duration,
        };
    }

    [SkippableFact]
    public async Task A_disc_track_does_not_keep_the_volume_and_the_equalizer_of_the_track_before_it()
    {
        NeedsFfmpeg();
        var shaped = Track("Dawn Patrol", seconds: 5, first: 4000);
        shaped.VolumeAdjustment = -50;
        shaped.EqPreset = "Rock";
        var disc = DiscTrack("Glass Harbor", seconds: 5, first: SecondFile);

        await InMusicAsync([shaped], app =>
        {
            app.Vm.PlayMusicItem(shaped);
            app.Until(() => app.Sink.Count > Rate / 4, "sound of the first track");

            app.Vm.PlayMusicItem(disc);
            app.Until(() => app.Shows("Glass Harbor") && app.Sink.SinceFlush().Count > Rate / 4, "sound of the disc track");

            var heard = app.Sink.SinceFlush();
            Assert.Equal(CountingSound.AsHeard(SecondFile, heard.Count), heard);
        });
    }

    [SkippableFact]
    public async Task A_skip_between_disc_tracks_while_paused_leaves_the_button_at_play()
    {
        NeedsFfmpeg();
        var first = DiscTrack("Dawn Patrol", seconds: 5, first: 0);
        var second = DiscTrack("Glass Harbor", seconds: 5, first: SecondFile);

        await InMusicAsync([], app =>
        {
            app.Vm.CdTrackList.Add(first);
            app.Vm.CdTrackList.Add(second);
            app.Vm.PlayMusicItem(first);
            app.Until(() => app.Sink.Count > 0, "the first sound");
            var pauseIcon = app.Vm.ButtonPlayPauseIcon;
            app.Vm.ButtonPlayPause();
            app.Until(() => app.Status == "Paused", "the pause");
            var playIcon = app.Vm.ButtonPlayPauseIcon;
            Assert.NotEqual(pauseIcon, playIcon);

            app.Vm.ButtonNextTrack();
            app.For(300);

            Assert.True(app.Shows("Glass Harbor"), "the display does not show the track that was skipped to");
            Assert.Equal("Paused", app.Status);
            Assert.Equal(playIcon, app.Vm.ButtonPlayPauseIcon);
        });
    }

    [SkippableFact]
    public async Task Sound_Check_turned_on_in_the_middle_of_a_track_is_heard_at_once()
    {
        NeedsFfmpeg();
        Settings.Set("OrgZ.NormalizeVolume", false);
        var track = Track("Dawn Patrol", seconds: 8, first: 4000);
        track.ReplayGainTrackGainDb = -6.0206;   // half the level

        await InMusicAsync([track], app =>
        {
            app.Vm.PlayMusicItem(track);
            app.Until(() => app.Sink.Count > Rate / 4, "sound");

            Settings.Set("OrgZ.NormalizeVolume", true);
            app.Vm.ApplySoundSettings();
            var before = app.Sink.Count;
            app.Until(() => app.Sink.Count > before + Rate, "a second more of sound");

            var heard = app.Sink.Everything();
            Assert.Equal(CountingSound.AsHeard(4000, Rate / 4), heard[..(Rate / 4)]);
            var last = heard.Count - 1;
            Assert.InRange(heard[last], (CountingSound.AsHeard(4000 + last) / 2) - 5000, (CountingSound.AsHeard(4000 + last) / 2) + 5000);
        });
    }

    // ── A file that cannot be played ──────────────────────────

    [SkippableFact]
    public async Task A_file_that_is_gone_is_told_in_the_status_line_and_nothing_is_heard()
    {
        NeedsFfmpeg();
        var track = Track("Dawn Patrol", seconds: 1);
        File.Delete(track.FilePath!);

        await InMusicAsync([track], app =>
        {
            app.Vm.PlayMusicItem(track);
            app.Until(() => app.Status == CannotPlay, "the message");

            Assert.Equal(0, app.Sink.Count);
            Assert.False(app.Vm.IsPlaybackLoading);
        });
    }

    [SkippableFact]
    public async Task A_file_that_is_not_sound_is_told_in_the_status_line_and_the_next_track_can_be_played()
    {
        NeedsFfmpeg();
        var broken = Track("Dawn Patrol", seconds: 1);
        File.WriteAllText(broken.FilePath!, "this is text, not a recording");
        var good = Track("Glass Harbor", seconds: 5, first: SecondFile);

        await InMusicAsync([broken, good], app =>
        {
            app.Vm.PlayMusicItem(broken);
            app.Until(() => app.Status == CannotPlay, "the message");

            app.Vm.PlayMusicItem(good);
            app.Until(() => app.Sink.Count > Rate / 4, "sound of the good track");

            var heard = app.Sink.Everything();
            Assert.Equal(CountingSound.AsHeard(SecondFile, heard.Count), heard);
            Assert.Equal("Playing", app.Status);
        });
    }

    // ── A window with no playback ─────────────────────────────

    [Fact]
    public async Task A_window_that_was_not_given_playback_ignores_the_play_button()
    {
        var track = Track("Dawn Patrol", seconds: 1);

        await _session.WithWindowAsync(() =>
        {
            var window = new Views.MainWindow(screenshotMode: true);
            window.ViewModel.SetItems([track]);
            return window;
        }, window =>
        {
            var vm = ((Views.MainWindow)window).ViewModel;
            vm.PlayMusicItem(track);
            vm.ButtonPlayPause();
            vm.Play();
            vm.Pause();
            vm.Stop();
            Dispatcher.UIThread.RunJobs();
            return 0;
        });
    }
}
