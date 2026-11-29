// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using LibVLCSharp.Shared;
using OrgZ.Services.Audiobooks;
using OrgZ.Services.DeviceHelper;
using System.Net.Http;
using Serilog;

namespace OrgZ.ViewModels;

/// <summary>Audio outputs: a lost output, AirPlay passwords, and the volume and transport keys of a remote speaker.</summary>
internal partial class MainWindowViewModel : ObservableObject, IDisposable
{
    // Receivers we've already prompted for this session, so a failing sink that keeps
    // retrying can't stack password dialogs on top of each other.
    private readonly HashSet<string> _airPlayPrompted = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reports an output that stopped working, and offers a password when that's the fix.
    /// </summary>
    private void HandleSinkFailure(Services.AudioOutput.SinkFailure failure)
    {
        if (failure.DeviceLost)
        {
            HandleLostOutput(failure);
            return;
        }

        UpdateMainStatus(failure.Reason);

        if (failure.NeedsPassword && _airPlayPrompted.Add(failure.SinkId))
        {
            Helpers.TaskObserver.FireAndForget(
                PromptForAirPlayPasswordAsync(failure.SinkId, failure.DisplayName, rejected: true),
                "AirPlay password prompt");
        }
    }

    /// <summary>What to do when an output's device goes away.</summary>
    internal enum LostOutputAction
    {
        /// <summary>Other outputs still play. Say which one went and carry on.</summary>
        ReportOnly,

        /// <summary>It was the only output: pause, then select the default output.</summary>
        PauseThenSwitch,

        /// <summary>It was the only output and live radio is playing: stop, then select the default output.</summary>
        StopThenSwitch,

        /// <summary>It was the only output and nothing is playing: select the default output now.</summary>
        SwitchNow,
    }

    /// <summary>
    /// The rule for a lost output, as a pure function. An iPod that loses its headphones pauses;
    /// it does not carry on through the speaker. Live radio cannot pause, so it stops, the same
    /// as the play/pause button does.
    /// </summary>
    internal static LostOutputAction DecideLostOutput(int outputsRemaining, bool isPlaying, bool isLiveRadio)
    {
        if (outputsRemaining > 0)
        {
            return LostOutputAction.ReportOnly;
        }

        if (!isPlaying)
        {
            return LostOutputAction.SwitchNow;
        }

        return isLiveRadio ? LostOutputAction.StopThenSwitch : LostOutputAction.PauseThenSwitch;
    }

    // Display name of an only-output that was lost while playing, until playback has actually
    // paused or stopped. The default output is selected at that point and not before, so no
    // buffer reaches it ahead of the user pressing play.
    private string? _lostOutputAwaitingPause;

    private bool IsLiveRadioPlaying => CurrentStation != null && _currentPodcastStream == null;

    private void HandleLostOutput(Services.AudioOutput.SinkFailure failure)
    {
        _audioOutput.Bus.Remove(failure.SinkId);

        var isPlaying = EngineActive ? _flacEngine!.IsPlaying : _player?.IsPlaying == true;

        switch (DecideLostOutput(_audioOutput.Bus.Sinks.Count, isPlaying, IsLiveRadioPlaying))
        {
            case LostOutputAction.ReportOnly:
            {
                UpdateMainStatus(failure.Reason);
            }
            break;

            case LostOutputAction.PauseThenSwitch:
            {
                _lostOutputAwaitingPause = failure.DisplayName;
                Pause();
            }
            break;

            case LostOutputAction.StopThenSwitch:
            {
                _lostOutputAwaitingPause = failure.DisplayName;
                Stop();
            }
            break;

            case LostOutputAction.SwitchNow:
            {
                _lostOutputAwaitingPause = failure.DisplayName;
                SwitchToDefaultOutputAfterLoss();
            }
            break;
        }
    }

    /// <summary>
    /// Second half of a lost-output recovery, run once playback has paused or stopped. No-op
    /// when no loss is pending.
    /// </summary>
    private void SwitchToDefaultOutputAfterLoss()
    {
        if (_lostOutputAwaitingPause is not { } lostName)
        {
            return;
        }

        _lostOutputAwaitingPause = null;

        var replacement = _audioOutput.SelectDefaultOutput();
        _log.Information("Output {Lost} was lost; default output is now {Replacement}", lostName, replacement ?? "(none)");
        UpdateMainStatus(replacement is null ? "No audio output device" : $"{lostName} disconnected");
    }

    /// <summary>Asks for the password of every selected receiver that advertises needing one.</summary>
    private async Task PromptForKnownAirPlayPasswordsAsync()
    {
        // Discovery is a background mDNS sweep; without a beat to land, the first pass sees
        // an empty device list and asks for nothing.
        await Task.Delay(TimeSpan.FromSeconds(3));

        foreach (var device in _audioOutput.AirPlayDevicesNeedingPassword())
        {
            if (_airPlayPrompted.Add(device.QualifiedId))
            {
                await PromptForAirPlayPasswordAsync(device.QualifiedId, device.DisplayName, rejected: false);
            }
        }
    }

    /// <summary>
    /// Prompts for a receiver's AirPlay password, stores it if asked, and rebuilds the sink
    /// so the handshake runs again with it.
    /// </summary>
    private async Task PromptForAirPlayPasswordAsync(string qualifiedId, string displayName, bool rejected)
    {
        if (_window is null)
        {
            return;
        }

        var (_, deviceId) = Services.AudioOutput.AudioDeviceInfo.SplitQualified(qualifiedId);
        var dialog = new Views.AirPlayPasswordDialog(displayName, rejected ? null : Services.AudioOutput.AirPlay.AirPlayCredentials.Get(deviceId));
        var password = await dialog.ShowDialog<string?>(_window);

        if (string.IsNullOrEmpty(password))
        {
            UpdateMainStatus($"{displayName} needs an AirPlay password to play.");
            return;
        }

        if (dialog.Remember && Services.AudioOutput.AirPlay.AirPlayCredentials.CanRemember)
        {
            Services.AudioOutput.AirPlay.AirPlayCredentials.Set(deviceId, password);
        }
        else
        {
            // Either the user declined to save it, or this platform has no secret store.
            // Keep it for the session either way - but never claim to have saved it.
            Services.AudioOutput.AirPlay.AirPlayCredentials.SetForSession(deviceId, password);

            if (dialog.Remember)
            {
                UpdateMainStatus($"{displayName}: no secure store on this system, so the password won't be remembered.");
            }
        }

        // The password is baked into the sink at construction, so retrying means rebuilding
        // it. Allow a fresh prompt afterwards in case this password is wrong too.
        _airPlayPrompted.Remove(qualifiedId);

        if (_audioOutput.RecreateSink(qualifiedId))
        {
            UpdateMainStatus($"Reconnecting to {displayName}...");
        }
    }

    /// <summary>
    /// Applies a volume level the OUTPUT DEVICE set - the Home app's slider or the HomePod's
    /// own touch controls.
    ///
    /// This is the DEVICE's own level, which is the per-sink volume - not CurrentVolume, the
    /// app-wide gain applied to samples before they reach any output. Driving the master
    /// slider from it would attenuate the audio a second time on top of the attenuation the
    /// speaker just applied itself, so the sink absorbs it and the app's slider stays put.
    ///
    /// Nothing is echoed back either: a reply would land on the device that just set it and
    /// the two would chase each other for as long as the user kept dragging.
    /// </summary>
    private void HandleRemoteVolume(string sinkId, float level)
    {
        _log.Information("Remote volume from {Sink}: {Percent}%", sinkId, (int)Math.Round(Math.Clamp(level, 0f, 1f) * 100));

        // The sink has already taken the level - it has to, or the next thing the app sends
        // would fight what the user just did on the speaker. What remains is to REMEMBER it,
        // so the output picker opens showing where the speaker actually is and the level
        // survives a restart. Deferred: someone dragging a slider on their phone produces a
        // stream of these, and settings.json does not need rewriting per pixel.
        _audioOutput.SavePersistedSelections(deferred: true);
    }

    /// <summary>
    /// Applies a transport command that came from an output device rather than from this app -
    /// currently an AirPlay receiver's Home-app buttons.
    ///
    /// Unknown codes are logged, not guessed at. Apple's command vocabulary is larger than the
    /// part anyone has documented, and acting on a misread command is worse than ignoring it -
    /// the log is how the set below grows.
    /// </summary>
    private void HandleRemoteCommand(string command)
    {
        switch (command)
        {
            case "play":
            {
                Play();
            }
            break;

            // "paus" is the event channel's spelling, "pause" is DACP's - the receiver uses
            // whichever it likes and both mean the same thing.
            case "paus":
            case "pause":
            {
                Pause();
            }
            break;

            // "plps" is the event channel's toggle, "playpause" is DACP's.
            case "plps":
            case "playpause":
            {
                ButtonPlayPause();
            }
            break;

            case "stop":
            {
                Stop();
            }
            break;

            // Skip has three spellings across the two control channels, and the four-letter
            // ones are not guessable from the others: a receiver sends "nitm"/"pitm" over the
            // event channel and "nextitem"/"previtem" over DACP.
            case "next":
            case "nitm":
            case "nextitem":
            {
                ButtonNextTrack();
            }
            break;

            case "prev":
            case "pitm":
            case "previtem":
            {
                ButtonPreviousTrack();
            }
            break;

            default:
            {
                _log.Information("Remote command not handled: {Command}", command);
            }
            break;
        }
    }
}
