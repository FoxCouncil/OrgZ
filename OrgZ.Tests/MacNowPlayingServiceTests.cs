// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace OrgZ.Tests;

/// <summary>
/// OrgZ's side of the macOS Now Playing widget, against the real system objects. What OrgZ
/// publishes is read back from <c>MPNowPlayingInfoCenter</c>, where the widget reads it. A
/// remote command (a media key, Control Center, AirPods) is sent the way macOS sends it: an
/// Objective-C message to the target object that OrgZ registered.
///
/// No test reports the state "Playing": on macOS that is what makes an app the one the
/// widget and the media keys belong to, and a test run must not take them from a player.
/// Each test leaves the info centre empty.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacNowPlayingServiceTests : IDisposable
{
    private const string Libobjc = "/usr/lib/libobjc.A.dylib";

    [DllImport(Libobjc, EntryPoint = "objc_getClass", CharSet = CharSet.Ansi)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(Libobjc, EntryPoint = "sel_registerName", CharSet = CharSet.Ansi)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr argument);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern long SendForLong(IntPtr receiver, IntPtr selector);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern long SendForLong(IntPtr receiver, IntPtr selector, IntPtr argument);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern void SendLong(IntPtr receiver, IntPtr selector, long argument);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern double SendForDouble(IntPtr receiver, IntPtr selector);

    private static void MacOnly() => Skip.IfNot(OperatingSystem.IsMacOS(), "The Now Playing widget is a macOS thing.");

    private readonly List<MacNowPlayingService> _services = [];

    private MacNowPlayingService NewService()
    {
        var service = new MacNowPlayingService();
        _services.Add(service);
        return service;
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        foreach (var service in _services)
        {
            service.Dispose();
        }

        // Leave the system as it was found: no track, no state.
        var center = InfoCenter();
        if (center != IntPtr.Zero)
        {
            Send(center, sel_registerName("setNowPlayingInfo:"), IntPtr.Zero);
            SendLong(center, sel_registerName("setPlaybackState:"), 0);
        }
    }

    private static IntPtr InfoCenter()
    {
        var type = objc_getClass("MPNowPlayingInfoCenter");
        return type == IntPtr.Zero ? IntPtr.Zero : Send(type, sel_registerName("defaultCenter"));
    }

    private static IntPtr NSString(string text)
    {
        var bytes = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            return Send(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), bytes);
        }
        finally
        {
            Marshal.FreeCoTaskMem(bytes);
        }
    }

    /// <summary>One value of what the widget is shown now, or zero where the key is not there.</summary>
    private static IntPtr Shown(string key)
    {
        var info = Send(InfoCenter(), sel_registerName("nowPlayingInfo"));
        return info == IntPtr.Zero ? IntPtr.Zero : Send(info, sel_registerName("objectForKey:"), NSString(key));
    }

    private static string? ShownText(string key)
    {
        var value = Shown(key);
        return value == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Send(value, sel_registerName("UTF8String")));
    }

    private static double? ShownNumber(string key)
    {
        var value = Shown(key);
        return value == IntPtr.Zero ? null : SendForDouble(value, sel_registerName("doubleValue"));
    }

    private static long ShownState() => SendForLong(InfoCenter(), sel_registerName("playbackState"));

    private const string Elapsed = "MPNowPlayingInfoPropertyElapsedPlaybackTime";
    private const string Rate = "MPNowPlayingInfoPropertyPlaybackRate";

    private static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    // ── What the widget is shown ──────────────────────────────

    [SkippableFact]
    public void A_track_is_shown_with_its_title_artist_album_and_length_at_the_start_and_not_running()
    {
        MacOnly();
        var service = NewService();

        service.SetMetadata("Downhill", "Night Drive", "Akina Pass", TimeSpan.FromSeconds(245));

        Assert.Equal("Downhill", ShownText("title"));
        Assert.Equal("Night Drive", ShownText("artist"));
        Assert.Equal("Akina Pass", ShownText("albumTitle"));
        Assert.Equal(245.0, ShownNumber("playbackDuration"));
        Assert.Equal(0.0, ShownNumber(Elapsed));
        Assert.Equal(0.0, ShownNumber(Rate));   // the widget counts time by itself when the rate is 1; sound has not begun
    }

    [SkippableFact]
    public void A_field_with_no_value_is_not_shown()
    {
        MacOnly();
        var service = NewService();

        service.SetMetadata("Eurobeat After Dark", null, "", null);   // a radio station: a title and no more

        Assert.Equal("Eurobeat After Dark", ShownText("title"));
        Assert.Null(ShownText("artist"));
        Assert.Null(ShownText("albumTitle"));
        Assert.Null(ShownNumber("playbackDuration"));
    }

    [SkippableFact]
    public void A_position_report_moves_the_time_and_keeps_the_track()
    {
        MacOnly();
        var service = NewService();
        service.SetMetadata("Downhill", "Night Drive", "Akina Pass", TimeSpan.FromSeconds(245));

        service.SetPlaybackPosition(TimeSpan.FromSeconds(42.5), rate: 1.0);

        Assert.Equal(42.5, ShownNumber(Elapsed));
        Assert.Equal(1.0, ShownNumber(Rate));
        Assert.Equal("Downhill", ShownText("title"));
        Assert.Equal(245.0, ShownNumber("playbackDuration"));
    }

    [SkippableTheory]
    [InlineData("Paused", 2)]
    [InlineData("Stopped", 3)]
    public void A_pause_or_a_stop_is_shown_and_stops_the_widgets_own_count_of_time(string status, long state)
    {
        MacOnly();
        var service = NewService();
        service.SetMetadata("Downhill", "Night Drive", "Akina Pass", TimeSpan.FromSeconds(245));
        service.SetPlaybackPosition(TimeSpan.FromSeconds(42), rate: 1.0);

        service.SetPlaybackStatus(status);

        Assert.Equal(state, ShownState());
        Assert.Equal(0.0, ShownNumber(Rate));
        Assert.Equal(42.0, ShownNumber(Elapsed));
        Assert.Equal("Downhill", ShownText("title"));
    }

    [SkippableFact]
    public void The_next_track_starts_at_zero_and_not_running()
    {
        MacOnly();
        var service = NewService();
        service.SetMetadata("Downhill", "Night Drive", "Akina Pass", TimeSpan.FromSeconds(245));
        service.SetPlaybackPosition(TimeSpan.FromSeconds(240), rate: 1.0);

        service.SetMetadata("Guard Rail", "Night Drive", "Akina Pass", TimeSpan.FromSeconds(198));

        Assert.Equal("Guard Rail", ShownText("title"));
        Assert.Equal(198.0, ShownNumber("playbackDuration"));
        Assert.Equal(0.0, ShownNumber(Elapsed));
        Assert.Equal(0.0, ShownNumber(Rate));
    }

    [SkippableFact]
    public void A_cover_that_arrives_after_the_track_is_added_to_it()
    {
        MacOnly();
        var service = NewService();
        service.SetMetadata("Downhill", "Night Drive", "Akina Pass", TimeSpan.FromSeconds(245));
        service.SetPlaybackPosition(TimeSpan.FromSeconds(12), rate: 1.0);
        Assert.Equal(IntPtr.Zero, Shown("artwork"));

        service.SetArtwork(TinyPng());

        Assert.NotEqual(IntPtr.Zero, Shown("artwork"));
        Assert.Equal("Downhill", ShownText("title"));
        Assert.Equal(12.0, ShownNumber(Elapsed));
    }

    [SkippableFact]
    public void A_cover_that_is_not_an_image_is_left_out_and_the_track_is_still_shown()
    {
        MacOnly();
        var service = NewService();

        service.SetMetadata("Downhill", "Night Drive", "Akina Pass", TimeSpan.FromSeconds(245), System.Text.Encoding.ASCII.GetBytes("this is text, not a picture"));

        Assert.Equal(IntPtr.Zero, Shown("artwork"));
        Assert.Equal("Downhill", ShownText("title"));
    }

    // ── What comes back from the system ───────────────────────

    private static List<string> Listen(MacNowPlayingService service)
    {
        var asked = new List<string>();
        service.PlayRequested += () => asked.Add("play");
        service.PauseRequested += () => asked.Add("pause");
        service.PlayPauseRequested += () => asked.Add("play or pause");
        service.NextRequested += () => asked.Add("next");
        service.PreviousRequested += () => asked.Add("previous");
        service.StopRequested += () => asked.Add("stop");
        return asked;
    }

    /// <summary>Sends a remote command as macOS does: the action message to the registered target. Returns the handler's status.</summary>
    private static long Command(MacNowPlayingService service, string action) => SendForLong(service.RemoteCommandTarget, sel_registerName(action), IntPtr.Zero);

    [SkippableTheory]
    [InlineData("handlePlay:", "play")]
    [InlineData("handlePause:", "pause")]
    [InlineData("handleTogglePlay:", "play or pause")]
    [InlineData("handleNext:", "next")]
    [InlineData("handlePrevious:", "previous")]
    [InlineData("handleStop:", "stop")]
    public void A_remote_command_asks_the_player_for_that_one_thing_and_reports_success(string action, string expected)
    {
        MacOnly();
        var service = NewService();
        var asked = Listen(service);

        var status = Command(service, action);

        Assert.Equal(0, status);   // MPRemoteCommandHandlerStatusSuccess: the widget shows the press as taken
        Assert.Equal([expected], asked);
    }

    [SkippableFact]
    public void The_registered_target_answers_to_each_command_macOS_is_told_to_send()
    {
        MacOnly();
        var service = NewService();

        // A command wired to an action the target does not have ends the app when it is pressed.
        foreach (var action in new[] { "handlePlay:", "handlePause:", "handleTogglePlay:", "handleNext:", "handlePrevious:", "handleStop:" })
        {
            var answers = Send(service.RemoteCommandTarget, sel_registerName("respondsToSelector:"), sel_registerName(action));
            Assert.True(((long)answers & 0xFF) != 0, $"The target has no method for {action}");
        }
    }

    [SkippableFact]
    public void A_closed_service_asks_for_nothing_and_shows_nothing_new()
    {
        MacOnly();
        var service = NewService();
        var asked = Listen(service);
        service.SetMetadata("Downhill", "Night Drive", "Akina Pass", TimeSpan.FromSeconds(245));

        service.Dispose();
        Command(service, "handlePlay:");   // macOS can still hold the target for a moment
        service.SetMetadata("Guard Rail", "Night Drive", "Akina Pass", TimeSpan.FromSeconds(198));
        service.SetPlaybackPosition(TimeSpan.FromSeconds(9), rate: 1.0);
        service.SetPlaybackStatus("Paused");

        Assert.Empty(asked);
        Assert.Equal("Downhill", ShownText("title"));
        Assert.Equal(0.0, ShownNumber(Elapsed));
    }

    [SkippableFact]
    public void A_second_service_after_the_first_was_closed_takes_the_commands()
    {
        MacOnly();
        var first = NewService();
        var askedOfFirst = Listen(first);
        first.Dispose();

        var second = NewService();
        var askedOfSecond = Listen(second);
        Command(second, "handleNext:");

        Assert.Empty(askedOfFirst);
        Assert.Equal(["next"], askedOfSecond);
    }
}
