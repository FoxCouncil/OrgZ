// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.AudioOutput;
using OrgZ.ViewModels;

namespace OrgZ.Tests;

/// <summary>
/// What happens when an output device goes away during playback.
///
/// Two rules are pinned here. The first tells a device that plays from one that only reports
/// its buffers finished - the unplugged device whose writes still succeed. The second is what
/// playback does about it: an iPod that loses its headphones pauses, it does not carry on
/// through the speaker.
/// </summary>
public sealed class LostOutputTests
{
    private const int CdBytesPerSecond = 44100 * 2 * 2;

    // ── Does the device really play? ──────────────────────────

    [Fact]
    public void A_buffer_that_took_its_own_length_to_finish_was_played()
    {
        var fiftyMs = CdBytesPerSecond / 20;

        Assert.False(DeviceLossRule.CompletedTooFast(TimeSpan.FromMilliseconds(50), fiftyMs, CdBytesPerSecond));
        Assert.False(DeviceLossRule.CompletedTooFast(TimeSpan.FromMilliseconds(200), fiftyMs, CdBytesPerSecond));
    }

    [Fact]
    public void A_buffer_reported_finished_at_once_was_not_played()
    {
        var fiftyMs = CdBytesPerSecond / 20;

        Assert.True(DeviceLossRule.CompletedTooFast(TimeSpan.FromMilliseconds(0.2), fiftyMs, CdBytesPerSecond));
        Assert.True(DeviceLossRule.CompletedTooFast(TimeSpan.FromMilliseconds(5), fiftyMs, CdBytesPerSecond));
    }

    [Fact]
    public void A_device_running_slightly_fast_is_not_mistaken_for_a_lost_one()
    {
        // A sound card's clock is never exactly the wall clock. A buffer that came back a
        // little early is ordinary drift.
        var fiftyMs = CdBytesPerSecond / 20;

        Assert.False(DeviceLossRule.CompletedTooFast(TimeSpan.FromMilliseconds(45), fiftyMs, CdBytesPerSecond));
    }

    [Theory]
    [InlineData(0, CdBytesPerSecond)]
    [InlineData(-1, CdBytesPerSecond)]
    [InlineData(8820, 0)]
    public void An_unknown_buffer_size_or_rate_decides_nothing(int bufferBytes, int bytesPerSecond)
    {
        Assert.False(DeviceLossRule.CompletedTooFast(TimeSpan.Zero, bufferBytes, bytesPerSecond));
    }

    // ── What playback does about it ───────────────────────────

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Other_outputs_still_playing_means_report_and_carry_on(bool isPlaying, bool isLiveRadio)
    {
        Assert.Equal(MainWindowViewModel.LostOutputAction.ReportOnly,
            MainWindowViewModel.DecideLostOutput(outputsRemaining: 1, isPlaying, isLiveRadio));
    }

    [Fact]
    public void Losing_the_only_output_while_playing_pauses_before_the_default_is_selected()
    {
        Assert.Equal(MainWindowViewModel.LostOutputAction.PauseThenSwitch,
            MainWindowViewModel.DecideLostOutput(outputsRemaining: 0, isPlaying: true, isLiveRadio: false));
    }

    [Fact]
    public void Live_radio_cannot_pause_so_it_stops()
    {
        Assert.Equal(MainWindowViewModel.LostOutputAction.StopThenSwitch,
            MainWindowViewModel.DecideLostOutput(outputsRemaining: 0, isPlaying: true, isLiveRadio: true));
    }

    [Fact]
    public void Losing_the_only_output_with_nothing_playing_selects_the_default_at_once()
    {
        Assert.Equal(MainWindowViewModel.LostOutputAction.SwitchNow,
            MainWindowViewModel.DecideLostOutput(outputsRemaining: 0, isPlaying: false, isLiveRadio: false));
    }
}
