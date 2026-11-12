// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.VisualTree;
using LibVLCSharp.Shared;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// A radio station's title and picture arrive as libVLC meta events, and libVLC raises
/// them on the thread that changed the value: its own input thread for a picture embedded
/// in the stream. These tests use the real libVLC and the real main window. A second
/// thread sets a value on a real Media, which is how libVLC's thread arrives in the app.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class RadioMetaTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    private static Media RadioMedia(LibVLC vlc) => new(vlc, "file:///orgz-radio-meta-test", FromType.FromLocation);

    /// <summary>Sets a meta value on another thread and waits for that thread, as long as <paramref name="limit"/>.</summary>
    private static bool SetFromAnotherThread(Media media, MetadataType type, string value, TimeSpan limit, out Thread thread)
    {
        using var done = new ManualResetEventSlim();
        var finished = done;
        thread = new Thread(() =>
        {
            media.SetMeta(type, value);
            try
            {
                finished.Set();
            }
            catch (ObjectDisposedException)
            {
                // The test stopped waiting.
            }
        })
        {
            IsBackground = true,
            Name = "stand-in for libVLC's input thread",
        };
        thread.Start();
        return done.Wait(limit);
    }

    private static bool Shows(Window window, string text) => window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text && t.IsEffectivelyVisible);

    /// <summary>
    /// A playback switch holds its lock across Play(next), and Play(next) waits for libVLC's
    /// input thread. A meta event that arrives on that thread meanwhile must come back
    /// without waiting for the switch, or neither side ever finishes and the window hangs.
    /// </summary>
    [SkippableFact]
    public async Task A_meta_event_on_libVLCs_thread_does_not_wait_for_a_playback_switch()
    {
        Skip.IfNot(_session.AudioLibraryLoaded, "libVLC is not on this computer");

        using var vlc = new LibVLC("--no-video");

        var cameBack = await _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
        {
            var vm = ((MainWindow)window).ViewModel;
            var media = RadioMedia(vlc);
            vm.AdoptRadioMediaForTests(media);

            var inTime = false;
            Thread? callback = null;
            vm.DuringPlaybackSwitchForTests(() =>
            {
                inTime = SetFromAnotherThread(media, MetadataType.NowPlaying, "Artist - Song", TimeSpan.FromSeconds(3), out callback);
            });

            // The switch is over. An event that did wait can finish now, before the window
            // closes and frees the Media under it.
            callback!.Join(TimeSpan.FromSeconds(10));
            return inTime;
        });

        Assert.True(cameBack, "The meta event was still waiting after 3 seconds while a playback switch held its lock");
    }

    [SkippableFact]
    public async Task A_title_set_on_libVLCs_thread_reaches_the_display()
    {
        Skip.IfNot(_session.AudioLibraryLoaded, "libVLC is not on this computer");

        using var vlc = new LibVLC("--no-video");

        var shown = await _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
        {
            var vm = ((MainWindow)window).ViewModel;
            var media = RadioMedia(vlc);
            vm.AdoptRadioMediaForTests(media);

            var before = Shows(window, "Night Drive");
            SetFromAnotherThread(media, MetadataType.NowPlaying, "The Band - Night Drive", TimeSpan.FromSeconds(10), out _);
            UxSession.Settle();
            return (before, Title: Shows(window, "Night Drive"), Artist: Shows(window, "The Band"));
        });

        Assert.False(shown.before);
        Assert.True(shown.Title, "The display does not show the title");
        Assert.True(shown.Artist, "The display does not show the artist");
    }

    [SkippableFact]
    public async Task A_title_set_on_the_UI_thread_reaches_the_display()
    {
        Skip.IfNot(_session.AudioLibraryLoaded, "libVLC is not on this computer");

        using var vlc = new LibVLC("--no-video");

        var shown = await _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
        {
            var vm = ((MainWindow)window).ViewModel;
            var media = RadioMedia(vlc);
            vm.AdoptRadioMediaForTests(media);

            // As the app injects a title the radio session read off the stream.
            media.SetMeta(MetadataType.NowPlaying, "The Band - Night Drive");
            UxSession.Settle();
            return (Title: Shows(window, "Night Drive"), Artist: Shows(window, "The Band"));
        });

        Assert.True(shown.Title, "The display does not show the title");
        Assert.True(shown.Artist, "The display does not show the artist");
    }

    /// <summary>A station that was switched away from can still raise an event. It changes nothing.</summary>
    [SkippableFact]
    public async Task A_late_title_from_a_station_that_was_replaced_is_not_shown()
    {
        Skip.IfNot(_session.AudioLibraryLoaded, "libVLC is not on this computer");

        using var vlc = new LibVLC("--no-video");
        using var replaced = RadioMedia(vlc);

        var shown = await _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
        {
            var vm = ((MainWindow)window).ViewModel;
            vm.AdoptRadioMediaForTests(replaced);

            var current = RadioMedia(vlc);
            vm.AdoptRadioMediaForTests(current);
            current.SetMeta(MetadataType.NowPlaying, "New Station - Current Song");
            UxSession.Settle();

            SetFromAnotherThread(replaced, MetadataType.NowPlaying, "Old Station - Late Song", TimeSpan.FromSeconds(10), out _);
            replaced.SetMeta(MetadataType.NowPlaying, "Old Station - Later Song");
            UxSession.Settle();

            return (Current: Shows(window, "Current Song"), Late: Shows(window, "Late Song") || Shows(window, "Later Song"));
        });

        Assert.True(shown.Current, "The current station's title is not on the display");
        Assert.False(shown.Late, "A title from the replaced station is on the display");
    }
}
