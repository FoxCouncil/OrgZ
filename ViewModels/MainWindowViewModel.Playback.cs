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

/// <summary>Playback: the engines, the transport, the display state of the player, and local file and disc playback.</summary>
internal partial class MainWindowViewModel : ObservableObject, IDisposable
{
    // Null in headless/screenshot mode (InitializePlayback is skipped); never
    // dereferenced there because no playback path runs.
    private LibVLC _vlc = null!;

    private MediaPlayer _player = null!;

    // Audio pipeline:
    //   LibVLC decodes → AudioTap (SetAudioCallbacks) → AudioSinkBus → sinks
    //                                               ↘ AudioAnalyzer (FFT)
    // The sink bus fans PCM out to every user-selected output device (waveOut
    // on Windows, CoreAudio on macOS, PulseAudio on Linux, AirPlay over LAN)
    // with per-device volume control.  The analyzer drives the VU meter.
    internal readonly OrgZ.Services.AudioOutput.AudioOutputManager _audioOutput = new();

    private OrgZ.Services.AudioVisualization.AudioTap _audioTap = null!;

    // Bit-perfect playback for local FLAC: bypasses libvlc (whose amem output
    // is 16-bit only) and decodes at native bit depth / sample rate. Null in
    // headless construction, same as _player.
    private PcmPlaybackEngine? _engine;

    /// <summary>True while the bit-perfect engine owns playback (playing or paused).</summary>
    private bool EngineActive => _engine?.IsActive == true;

    private Media? _currentMedia;

    // Tracks the MetaChanged delegate attached to _currentMedia (radio path only).
    // Captured so the Media's retirement can detach it before Dispose() - no closure
    // left behind per switch, no late event for a freed Media.
    private EventHandler<MediaMetaChangedEventArgs>? _currentMediaMetaHandler;

    // Serializes the swap of _currentMedia + _player.Play() + DeferDispose so
    // concurrent paths can't interleave the steps and orphan a Media reference
    // or call Play() while libvlc is still transitioning off the previous one.
    //
    // It is held across Play(), which waits for libVLC's input thread. So code that
    // runs on a libVLC thread (an event callback) never takes it, and code that holds
    // it never detaches an event: either one is a wait that does not end. See
    // RadioMetaHandler.
    private readonly Lock _playbackSwitchLock = new();

    // One-shot guard: when we Stop() the player to switch tracks (so the old audio cuts
    // immediately), the resulting Stopped event must NOT tear down the loading state - the
    // barber pole should run continuously until the new track's audio starts. Set right
    // before such a Stop(); the Stopped handler consumes it and bails.
    private bool _suppressStoppedLoadingClear;

    // Monotonic playback "epoch". Bumped at the start of every playback (and on stop) so
    // in-flight async work for a superseded playback - chiefly a streamed podcast's redirect
    // resolve - can detect it's stale and bail instead of yanking the user off whatever they
    // started in the meantime. Read/written on the UI thread only.
    private int _playbackEpoch;

    // Podcast resume: where to seek the just-started episode to (set when it begins, applied
    // once audio starts), and a throttle on how often we persist the live position.
    private long? _pendingResumeMs;

    private long _lastPodcastSaveMs;

    // Audiobook resume rides the same _pendingResumeMs; its own save throttle.
    private long _lastAudiobookSaveMs;

    private int NewPlaybackEpoch() => ++_playbackEpoch;

    /// <summary>
    /// Duration captured during MediaChanged (or seeded by API for podcasts)
    /// but held back from the LCD until the first audio buffer reaches the
    /// tap. The AudioStarted handler writes this into
    /// <see cref="CurrentTrackDuration"/> at the moment the loading indicator
    /// clears, so time labels stay blank during the load.
    /// </summary>
    private long? _pendingDurationMs;

    /// <summary>
    /// Promotes <see cref="_pendingDurationMs"/> to the LCD if it's set AND
    /// playback has actually started. Both MediaChanged and AudioStarted
    /// funnel through here -- the race between the two doesn't matter
    /// because whichever lands last (with both signals satisfied) wins.
    /// </summary>
    private void ApplyPendingDuration()
    {
        if (IsPlaybackLoading)
        {
            return;
        }

        if (_pendingDurationMs is not { } d || d <= 0)
        {
            return;
        }

        CurrentTrackDuration = FormatHelper.FormatDurationCompact(d);
        CurrentTrackDurationNumber = d;
        _pendingDurationMs = null;
    }

    /// <summary>
    /// Plays a whole book - its chapter files queued in order, resuming at the furthest
    /// chapter the listener reached (the within-chapter seek rides the chapter's own
    /// LastPositionMs in ExecutePlayMusic). A finished or fresh book starts at chapter one.
    /// </summary>
    internal void PlayBook(OwnedBook? book)
    {
        if (book is null || book.Chapters.Count == 0)
        {
            return;
        }

        var chapters = book.Chapters.ToList();
        var start = chapters[Services.Audiobooks.AudiobookLibrary.ResumeChapterIndex(chapters)];
        _playbackContext?.Release();
        _playbackContext = new PlaybackContext(chapters, start) { RepeatMode = RepeatMode };
        _playbackOriginViewKey = SelectedSidebarItem?.ViewConfigKey;
        OnPropertyChanged(nameof(PlaybackContextUpcoming));
        ExecutePlayMusic(start);
    }

    // -- Playback State --

    [ObservableProperty]
    private bool _isBackTrackButtonEnabled = false;

    // (No play-button IsEnabled property: the button is always live - with nothing
    // loaded it starts the selection, and with an empty library it no-ops harmlessly.
    // The old bound-but-never-driven flag just froze it permanently enabled anyway.)

    [ObservableProperty]
    private bool _isNextTrackButtonEnabled = false;

    [ObservableProperty]
    private string _buttonPlayPauseIcon = ICON_PLAY;

    [ObservableProperty]
    private Thickness _buttonPlayPausePadding;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentTrackDurationDisplay))]
    private long _currentTrackTimeNumber = 0;

    [ObservableProperty]
    private string _currentTrackTime = "00:00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLcdIdle), nameof(IsLcdPlaybackIdle), nameof(IsLcdPlaybackActive), nameof(ShowLcdCycleButton))]
    private string _currentTrackLine1 = string.Empty;

    /// <summary>
    /// True when there's no active track on the LCD (fresh boot, after Stop,
    /// between tracks before metadata lands). LcdDisplay shows a centered
    /// BW app icon over the Playback page in this state.
    /// </summary>
    public bool IsLcdIdle => string.IsNullOrEmpty(CurrentTrackLine1);

    /// <summary>
    /// Playback page is active AND there's no track loaded - the LCD body
    /// should show the BW app icon instead of empty text rows.
    /// </summary>
    public bool IsLcdPlaybackIdle => IsLcdPlayback && IsLcdIdle;

    /// <summary>
    /// Playback page is active AND a track is loaded - the standard track
    /// text + seek bar should render.
    /// </summary>
    public bool IsLcdPlaybackActive => IsLcdPlayback && !IsLcdIdle;

    [ObservableProperty]
    private string _currentTrackLine2 = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentTrackDurationDisplay))]
    private string _currentTrackDuration = "00:00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentTrackDurationDisplay))]
    private long _currentTrackDurationNumber = 0;

    /// <summary>
    /// Right-side time label toggles between total duration ("3:45") and
    /// remaining-time countdown ("-1:22") when the user clicks on it. Persists
    /// across tracks within a session - most apps keep this preference sticky.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentTrackDurationDisplay))]
    private bool _showRemainingTime = true;

    /// <summary>
    /// Renders the right-side LCD time label. Honours <see cref="ShowRemainingTime"/>
    /// and falls back to the raw duration string when there's no track loaded
    /// (durationNumber == 0) - the "-X:XX" form would be meaningless there.
    /// </summary>
    public string CurrentTrackDurationDisplay
    {
        get
        {
            // Both branches return the duration string with one leading character
            // so toggling between them never changes the rendered width - only
            // the leading glyph swaps between "-" (remaining) and " " (total).
            if (!ShowRemainingTime || CurrentTrackDurationNumber <= 0)
            {
                return " " + CurrentTrackDuration;
            }
            var remainingMs = Math.Max(0, CurrentTrackDurationNumber - CurrentTrackTimeNumber);
            return "-" + FormatHelper.FormatDurationCompact(remainingMs);
        }
    }

    internal void ToggleDurationDisplay() => ShowRemainingTime = !ShowRemainingTime;

    [ObservableProperty]
    private uint _currentVolume = (uint)Settings.Get("OrgZ.Volume", 100);

    private uint _previousVolume;

    [ObservableProperty]
    private Bitmap? _currentAlbumArt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSeekSlider), nameof(ShowBarberPole))]
    private bool _isSeekEnabled = true;

    /// <summary>
    /// True while the player is preparing media -- between the Play() call and
    /// the first PCM buffer reaching <see cref="AudioTap"/>. Covers every kind
    /// of "load": network buffering for radio / podcasts, disk read for music
    /// on slow HDDs, the CD spinning up to deliver the first sector. Drives
    /// the LCD's barber pole at 2x speed as a buffering cue, and flips the
    /// seek-bar slot from the slider to the barber pole regardless of whether
    /// the source supports seeking.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSeekSlider), nameof(ShowBarberPole))]
    private bool _isPlaybackLoading;

    /// <summary>
    /// LCD seek slider is shown when the source supports seeking AND playback
    /// has actually begun. During the load (<see cref="IsPlaybackLoading"/>) it
    /// hides so the barber pole owns the slot.
    /// </summary>
    public bool ShowSeekSlider => IsSeekEnabled && !IsPlaybackLoading;

    /// <summary>
    /// LCD barber-pole indicator: visible during the load AND for live radio
    /// streams (which never expose a duration). One animation, one stripe
    /// pattern, two speeds chosen by the .loading class on the rectangle.
    /// </summary>
    public bool ShowBarberPole => IsPlaybackLoading || !IsSeekEnabled;

    /// <summary>
    /// Streaming Buffer Size (Settings > Playback) as libvlc caching milliseconds.
    /// Each call site passes its tuned Medium value; the other tiers scale around it,
    /// so the LAN-share and internet-stream baselines keep their ratio.
    /// </summary>
    private static long StreamingBufferMs(long mediumMs)
    {
        var factor = Settings.Get("OrgZ.StreamingBufferSize", "Medium") switch
        {
            "Small" => 0.5,
            "Large" => 2.0,
            "Extra Large" => 4.0,
            _ => 1.0,
        };

        return (long)(mediumMs * factor);
    }

    /// <summary>Runs while the window is already up; null until it finishes.</summary>
    private Task? _playbackInit;

    /// <summary>
    /// Blocks until the playback engine exists. Every path that touches the player calls
    /// this first, so deferring LibVLC can't turn into a null-reference race.
    ///
    /// In practice it returns instantly: the engine is ready long before a user has found
    /// a track to double-click. It only ever actually waits on a cold first launch, where
    /// the alternative was staring at nothing for twenty seconds anyway.
    /// </summary>
    private void EnsurePlaybackReady()
    {
        try
        {
            _playbackInit?.Wait();
        }
        catch (Exception ex)
        {
            // A failed engine must not take the app with it - playback stays dead, the
            // rest of OrgZ (library, tagging, burning) keeps working.
            _log.Error(ex, "Playback engine failed to initialize");
        }
    }

    private void InitializePlayback()
    {
        _vlc = new();
        _vlc.SetAppId("com.foxcouncil.orgz", App.Version, "Assets/app.ico");
        _vlc.SetUserAgent($"OrgZ {App.Version}", $"orgz{App.Version}/player");

        _player = new(_vlc);
        // LibVLC's own volume is pinned at 100% - the audio tap sits
        // downstream of LibVLC's volume filter, so any attenuation at this
        // level would hit the FFT analyzer and make the VU meter scale
        // with the user's volume slider.  Volume is applied only in the
        // sink bus (MasterVolume) and per-sink, which sit after the tap.
        _player.Volume = 100;

        // Attach the audio tap before any Play() call - LibVLC only routes
        // samples through SetAudioCallbacks for media that start playing
        // after the callbacks were registered.  Once wired, every track the
        // user plays funnels through the sink bus (audible on selected
        // devices) and the FFT analyzer (VU-meter data).
        _audioTap = new OrgZ.Services.AudioVisualization.AudioTap(_audioOutput.Bus);
        _audioTap.Attach(_player);

        // An output that can't open (AirPlay refusing a hi-res track, a receiver that wants
        // pairing) is silence on that device. Say so - the failure used to reach the log only,
        // which from the user's chair is indistinguishable from a broken app.
        _audioOutput.Bus.SinkFailed += (_, failure) => UI(() => HandleSinkFailure(failure));

        // An AirPlay receiver can drive playback back the other way - the Home app's tile has
        // real transport buttons. They land on the same handlers as the lock screen's.
        _audioOutput.Bus.RemoteCommand += (_, command) => UI(() => HandleRemoteCommand(command));

        // The speaker's own volume - the Home app slider, or a touch on the HomePod itself.
        _audioOutput.Bus.RemoteVolume += (_, change) => UI(() => HandleRemoteVolume(change.SinkId, change.Level));

        _audioOutput.LoadAndApplyPersistedSelections();
        UpdateMasterVolume();

        // Ask up front for receivers that ADVERTISE a password we don't have yet. Waiting
        // for the handshake to fail would work, but each wrong-credential attempt counts
        // against the receiver's brute-force lockout, and a HomePod locks pairing for
        // minutes once tripped.
        Helpers.TaskObserver.FireAndForget(PromptForKnownAirPlayPasswordsAsync(), "AirPlay password preflight");

        // The engine for FLAC files and CD tracks. It shares the tap (VU/visualizers) and
        // the sink bus with the VLC path; its events funnel into the same handlers.
        _engine = new PcmPlaybackEngine(_audioOutput.Bus, _audioTap);
        _engine.TimeChanged += ms => UI(() => HandlePlaybackTime(ms, (long)(CurrentPlayingItem?.Duration?.TotalMilliseconds ?? 0)));
        _engine.EndReached += () => UI(HandlePlaybackEnded);
        _engine.EncounteredError += msg => UI(() =>
        {
            IsPlaybackLoading = false;
            _log.Warning("Playback engine error: {Message}", msg);
            UpdateMainStatus("Couldn't play this — the media source couldn't be opened.");
        });

        // First-audio signal: libvlc fires Playing as soon as it thinks it has
        // a Media to play -- often before any PCM has actually reached the tap.
        // Hook the audio path itself so the loading-state indicator and the
        // empty LCD time labels persist until sound is genuinely flowing.
        _audioTap.AudioStarted += () => UI(() =>
        {
            IsPlaybackLoading = false;
            ApplyPendingDuration();
            // Seek to the saved podcast resume point now that the stream is playable.
            if (_pendingResumeMs is { } resumeMs)
            {
                _pendingResumeMs = null;
                try
                {
                    if (_player.IsSeekable)
                    {
                        _player.Time = resumeMs;
                    }
                }
                catch { /* media not seekable yet - leave at start */ }
            }
        });

        _player.EndReached += (s, e) => UI(HandlePlaybackEnded);

        _player.Paused += (s, e) => UI(UiShowPaused);

        // Don't clear IsPlaybackLoading on Playing -- libvlc fires it the
        // instant it has a Media, which can be well before actual audio
        // reaches the tap. AudioTap.AudioStarted is the precise signal.
        _player.Playing += (s, e) => UI(UiShowPlaying);

        _player.TimeChanged += (s, e) => UI(() => HandlePlaybackTime(e.Time, _player.Length));

        _player.Stopped += (s, e) => UI(() =>
        {
            // A Stop() we issued to switch tracks - keep the loading/barber-pole state and
            // the now-playing UI we just set for the incoming track.
            if (_suppressStoppedLoadingClear)
            {
                _suppressStoppedLoadingClear = false;
                return;
            }

            // The engine stopping VLC as it takes over must not repaint the
            // stopped UI over the track the engine is about to play.
            if (EngineActive)
            {
                return;
            }

            UiShowStopped();
        });

        // libvlc reports open/decode failures asynchronously on this event rather
        // than throwing from Play(), so without a handler a bad source (a dead
        // CDN, an unsupported codec, a redirect chain VLC won't follow) failed
        // silently - the UI just sat there. Surface it.
        _player.EncounteredError += (s, e) => UI(() =>
        {
            IsPlaybackLoading = false;
            _log.Warning("LibVLC EncounteredError — media source could not be opened");
            UpdateMainStatus("Couldn't play this — the media source couldn't be opened.");
        });

        _player.MediaChanged += (s, e) => UI(async () =>
        {
            if (e.Media == null)
            {
                CurrentTrackLine1 = string.Empty;
                CurrentTrackLine2 = string.Empty;

                UpdateMainStatus("Ready");

                return;
            }

            if (CurrentStation != null)
            {
                CurrentTrackDuration = "LIVE";
                CurrentTrackDurationNumber = 0;
                IsSeekEnabled = false;

                CurrentTrackLine1 = CurrentStation.Title ?? "Unknown Station";
                CurrentTrackLine2 = FormatTags(CurrentStation.Tags);

                return;
            }

            // CD tracks set their own display values in ExecutePlayCd - don't overwrite
            if (CurrentPlayingItem?.Source == "cdda")
            {
                if (e.Media != null && e.Media.Duration > 0)
                {
                    _pendingDurationMs = e.Media.Duration;
                    ApplyPendingDuration();
                }
                return;
            }

            // Podcast streams: keep the title/feed we set in PlayPodcastEpisodeStream
            // and pick up the duration libvlc now has. Stop here so the music
            // branch below doesn't overwrite the LCD with "Unknown Title".
            if (_currentPodcastStream is { } ps)
            {
                IsSeekEnabled = true;

                if (e.Media != null && e.Media.ParsedStatus != MediaParsedStatus.Done)
                {
                    _ = await e.Media.Parse();
                }

                // Cache duration -- prefer libvlc's measurement, fall back to
                // the API's reported value for streams libvlc can't measure.
                // AudioStarted writes it to the LCD when audio actually flows.
                long? vlcDurMs = e.Media != null && e.Media.Duration > 0 ? e.Media.Duration : null;
                long apiDurMs = (long)ps.Episode.DurationSec * 1000;
                _pendingDurationMs = vlcDurMs ?? (apiDurMs > 0 ? apiDurMs : null);
                ApplyPendingDuration();

                CurrentTrackLine1 = ps.Episode.Title ?? string.Empty;
                CurrentTrackLine2 = ps.Feed.Title ?? string.Empty;
                return;
            }

            // Device tracks: set metadata from the MediaItem (populated during scan),
            // append the device name to Line2.
            if (CurrentPlayingItem?.Source?.StartsWith("device:") == true)
            {
                IsSeekEnabled = true;

                if (e.Media != null)
                {
                    if (e.Media.ParsedStatus != MediaParsedStatus.Done)
                    {
                        _ = await e.Media.Parse();
                    }
                    _pendingDurationMs = e.Media.Duration > 0
                        ? e.Media.Duration
                        : CurrentPlayingItem?.Duration is { TotalMilliseconds: > 0 } deviceKnown ? (long)deviceKnown.TotalMilliseconds : null;
                    ApplyPendingDuration();
                }

                var mountPath = CurrentPlayingItem!.Source["device:".Length..];
                string deviceLabel = mountPath.TrimEnd('\\', '/');
                if (_connectedDevices.TryGetValue(mountPath, out var dev))
                {
                    deviceLabel = dev.Name;
                }

                CurrentTrackLine1 = CurrentPlayingItem.Title ?? "Unknown Title";
                var devArtist = CurrentPlayingItem.Artist ?? "Unknown Artist";
                var devAlbum = CurrentPlayingItem.Album;
                var devParts = string.IsNullOrWhiteSpace(devAlbum) ? devArtist : $"{devArtist} \u2014 {devAlbum}";
                CurrentTrackLine2 = $"{devParts} ({deviceLabel})";
                return;
            }

            IsSeekEnabled = true;

            if (e.Media.ParsedStatus != MediaParsedStatus.Done)
            {
                _ = await e.Media.Parse();
            }

            // libvlc first, then the item's own known duration - an HTTP share stream
            // often parses with no duration at all, which took the LCD total (and the
            // seek bar with it) even though the catalogue delivered the real length.
            _pendingDurationMs = e.Media.Duration > 0
                ? e.Media.Duration
                : CurrentFileItem?.Duration is { TotalMilliseconds: > 0 } known ? (long)known.TotalMilliseconds : null;
            ApplyPendingDuration();

            CurrentTrackLine1 = CurrentFileItem?.Title ?? "Unknown Title";
            var artist = CurrentFileItem?.Artist ?? "Unknown Artist";
            var album = CurrentFileItem?.Album;
            CurrentTrackLine2 = string.IsNullOrWhiteSpace(album) ? artist : $"{artist} \u2014 {album}";
        });

        // Linux shell integration - GNOME/KDE/XFCE media keys + panel widgets. Failure
        // here is non-fatal: if the session bus isn't reachable the service quietly
        // disables itself and the rest of the app keeps working.
        // Linux shell integration - GNOME/KDE/XFCE media keys + panel widgets. MPRIS's D-Bus
        // connect happens in InitializeAsync; failure there is non-fatal (it disables itself).
        if (OperatingSystem.IsLinux())
        {
            var mpris = new MprisService();
            _nowPlaying = mpris;
            WireNowPlaying(mpris);
            FireAndForget(mpris.InitializeAsync(), "MPRIS init");
        }

        // macOS Control Center / lock screen / media-key widget (MPNowPlayingInfoCenter).
        if (OperatingSystem.IsMacOS())
        {
            var mac = new MacNowPlayingService();
            _nowPlaying = mac;
            WireNowPlaying(mac);
        }
    }

    /// <summary>
    /// Routes an OS now-playing backend's transport events to the player, marshalling each onto
    /// the UI thread - MPRIS fires on the D-Bus worker thread and SMTC on a COM thread, so a
    /// direct call would touch Avalonia bindings cross-thread. A backend that never raises a
    /// given event (e.g. SMTC has no Raise) simply never triggers that handler.
    /// </summary>
    private void WireNowPlaying(INowPlayingIntegration np)
    {
        np.PlayRequested      += () => Dispatcher.UIThread.Post(Play);
        np.PauseRequested     += () => Dispatcher.UIThread.Post(Pause);
        np.PlayPauseRequested += () => Dispatcher.UIThread.Post(ButtonPlayPause);
        np.NextRequested      += () => Dispatcher.UIThread.Post(ButtonNextTrack);
        np.PreviousRequested  += () => Dispatcher.UIThread.Post(ButtonPreviousTrack);
        np.StopRequested      += () => Dispatcher.UIThread.Post(Stop);
        np.RaiseRequested     += () => Dispatcher.UIThread.Post(() =>
        {
            // Show() first: minimize-to-tray Hide()s the window, and a hidden window is
            // unmapped - un-minimizing and activating it does nothing, so a Raise from a
            // second launch (or the desktop's media controls) would leave the user with a
            // running app they cannot get back on screen.
            _window.Show();

            if (_window.WindowState == Avalonia.Controls.WindowState.Minimized)
            {
                _window.WindowState = Avalonia.Controls.WindowState.Normal;
            }
            _window.Activate();
        });
    }

#if WINDOWS
    internal void InitializeSmtc(IntPtr hwnd)
    {
        var smtc = new SmtcNowPlaying();
        // The diagnostics are an acronym plus a raw HRESULT - a log line, not a status bar the
        // user reads. Only the failure gets a plain-language line, and success says nothing.
        if (!smtc.Initialize(hwnd))
        {
            _log.Warning("{Diagnostics}", smtc.Diagnostics ?? "SMTC: Init failed (unknown)");
            UpdateMainStatus("Windows media controls unavailable.");
            smtc.Dispose();
            return;
        }

        _log.Information("{Diagnostics}", smtc.Diagnostics ?? "SMTC: OK");

        // Connecting SMTC as the now-playing surface is what finally feeds it metadata + status,
        // not just the transport buttons WireNowPlaying hooks up.
        WireNowPlaying(smtc);
        _nowPlaying = smtc;
    }

    internal void InitializeThumbBar(IntPtr hwnd)
    {
        _thumbBarService = new TaskbarThumbBarService();
        if (!_thumbBarService.Initialize(hwnd))
        {
            _thumbBarService.Dispose();
            _thumbBarService = null;
            return;
        }

        _thumbBarService.PlayPauseRequested += ButtonPlayPause;
        _thumbBarService.NextRequested += ButtonNextTrack;
        _thumbBarService.PreviousRequested += ButtonPreviousTrack;
    }
#endif

    private MediaKind? GetEffectiveKind()
    {
        var kind = SelectedSidebarItem?.Kind;

        if (kind != null)
        {
            return kind;
        }

        // In Favorites or other mixed views, infer from what's playing or selected
        if (CurrentPlayingItem != null && (_player?.IsPlaying == true || _player?.State == LibVLCSharp.Shared.VLCState.Paused))
        {
            return CurrentPlayingItem.Kind;
        }

        return SelectedItem?.Kind;
    }

    [RelayCommand]
    public void ButtonPreviousTrack()
    {
        EnsurePlaybackReady();
        if (_playbackContext == null || !_playbackContext.HasPrevious)
        {
            return;
        }

        _pauseWhenNextTrackStarts = IsPausedNow;
        var prev = _playbackContext.MovePrevious()!;
        ExecutePlayItem(prev);
    }

    /// <summary>
    /// Whether playback is loaded but paused, on either engine. Skipping tracks while paused has to
    /// LAND paused - stepping through a queue looking for something shouldn't start blasting audio.
    /// </summary>
    private bool IsPausedNow => IsPausedState(_engine?.IsPaused == true, EngineActive, _player?.State);

    /// <summary>
    /// Pure form of <see cref="IsPausedNow"/>, so the rule is testable without a live engine.
    /// The FLAC engine's own paused flag wins when it owns playback; libvlc's state is only
    /// meaningful when it does.
    /// </summary>
    internal static bool IsPausedState(bool flacPaused, bool flacEngineActive, LibVLCSharp.Shared.VLCState? vlcState)
    {
        if (flacEngineActive)
        {
            return flacPaused;
        }

        return flacPaused || vlcState == LibVLCSharp.Shared.VLCState.Paused;
    }

    /// <summary>
    /// Set when a track change is initiated from a paused state; consumed by
    /// <see cref="UiShowPlaying"/>, which pauses the newly started track.
    ///
    /// It pauses on the "playing" transition rather than before starting, because neither engine
    /// can load a track without starting it - and that transition fires once libvlc has the media
    /// but before audio reaches the tap, so nothing is actually heard.
    /// </summary>
    private bool _pauseWhenNextTrackStarts;

    [RelayCommand]
    public void ButtonPlayPause()
    {
        EnsurePlaybackReady();
        UI(() =>
        {
            if (_player == null)
            {
                return;
            }

            // An explicit press outranks a pending skip-while-paused. Without this, a track that
            // never reaches "playing" (missing file, dead share) would leave the flag armed and
            // silently pause whatever the user pressed play on next.
            _pauseWhenNextTrackStarts = false;

            // Pause / resume / stop always acts on what is actually playing - never on the
            // active view. A pause request must never be ignored because the user happens to
            // be looking at a different page (e.g. browsing Podcasts while music plays). The
            // view's kind is consulted only to decide what to START when nothing is loaded.

            // Radio can't truly pause a live stream - toggling stops it (and re-plays to
            // resume). Captured to a local so nullable flow holds; guarded so a podcast is
            // never mistaken for radio.
            var station = CurrentStation;
            if (station != null && _currentPodcastStream == null)
            {
                if (_player.IsPlaying)
                {
                    Stop();
                }
                else
                {
                    PlayRadioStation(station);
                }
                return;
            }

            // Anything playing - music, CD, device track, or podcast - pauses. No exceptions,
            // no view checks. This is the line that must never be skipped.
            if (EngineActive ? _engine!.IsPlaying : _player.IsPlaying)
            {
                Pause();
                return;
            }

            // Paused or stopped with a track still loaded - resume / restart it.
            if (_player.State == LibVLCSharp.Shared.VLCState.Paused
                || _engine?.IsPaused == true
                || _currentPodcastStream != null
                || CurrentFileItem != null
                || CurrentPlayingItem != null)
            {
                Play();
                return;
            }

            // Nothing loaded - start something based on the active view / selection.
            var kind = GetEffectiveKind();
            if (kind == MediaKind.Radio)
            {
                if (SelectedItem?.Kind == MediaKind.Radio)
                {
                    PlayRadioStation(SelectedItem);
                }
                else if (DisplayedItems.FirstOrDefault() is { } firstStation)
                {
                    PlayRadioStation(firstStation);
                }
                return;
            }

            if (SelectedItem?.Kind == MediaKind.Music)
            {
                PlayMusicItem(SelectedItem);
            }
            else if (DisplayedItems.FirstOrDefault() is { } firstTrack)
            {
                PlayMusicItem(firstTrack);
            }
        });
    }

    [RelayCommand]
    public void ButtonNextTrack()
    {
        EnsurePlaybackReady();
        if (_playbackContext == null || !_playbackContext.HasNext)
        {
            return;
        }

        _pauseWhenNextTrackStarts = IsPausedNow;
        var next = _playbackContext.MoveNext()!;
        ExecutePlayItem(next);
    }

    /// <summary>
    /// Announces the current track to the OS media surface AND to the audio sinks.
    ///
    /// Both need it for the same reason the lock screen does, but a network sink needs one
    /// thing the OS doesn't: the duration. An AirPlay receiver schedules the end of the
    /// stream from the track length, so a speaker that is never told stops pulling audio
    /// partway through every track.
    /// </summary>
    private void PushNowPlaying(NowPlayingMetadata metadata)
    {
        _nowPlaying?.SetMetadata(metadata);
        _audioOutput.Bus.SetTrackInfo(metadata.Title, metadata.Artist, metadata.Album, metadata.Duration, metadata.ArtBytes);
    }

    private void PlayItem(MediaItem item)
    {
        switch (item.Kind)
        {
            // Podcasts (and audiobooks) on a device are local files - same play path as music.
            // Streamed library podcasts go through PodcastsPanel, not here.
            case MediaKind.Music:
            case MediaKind.Podcast:
            case MediaKind.Audiobook:
            {
                PlayMusicItem(item);
                break;
            }

            case MediaKind.Radio:
            {
                PlayRadioStation(item);
                break;
            }
        }
    }

    private void ExecutePlayItem(MediaItem item)
    {
        // CD tracks are MediaKind.Music but use StreamUrl instead of FilePath
        if (item.Source == "cdda")
        {
            ExecutePlayCd(item);
            return;
        }

        // Device tracks (iPod/Rockbox) are MediaKind.Music with Source="device:{mountPath}"
        if (item.Source?.StartsWith("device:") == true)
        {
            ExecutePlayDeviceTrack(item);
            return;
        }

        switch (item.Kind)
        {
            // Local audiobooks (and any local podcast file) are files like music - without these
            // cases the auto-advance path (EndReached → MoveNext) silently dropped them.
            case MediaKind.Music:
            case MediaKind.Podcast:
            case MediaKind.Audiobook:
            {
                ExecutePlayMusic(item);
                break;
            }

            case MediaKind.Radio:
            {
                ExecutePlayRadio(item);
                break;
            }
        }
    }

    /// <summary>
    /// Plays a track from a connected device (iPod/Rockbox). Delegates to
    /// ExecutePlayMusic for the actual playback - the MediaChanged handler detects
    /// device sources and appends the device label to Line2.
    /// </summary>
    private void ExecutePlayDeviceTrack(MediaItem item)
    {
        ExecutePlayMusic(item);
    }

    /// <summary>
    /// True when the engine plays this item: a local FLAC file, mono or stereo, with an
    /// ffmpeg program there to decode it. It comes out at its own bit depth and sample rate.
    /// Everything else stays on the VLC path.
    /// </summary>
    internal static bool CanPlayThroughEngine(MediaItem item)
    {
        return item.Kind is MediaKind.Music or MediaKind.Audiobook
            && item.Source == null
            && !string.IsNullOrEmpty(item.FilePath)
            && string.Equals(item.Extension, ".flac", StringComparison.OrdinalIgnoreCase)
            && item.AudioChannels is null or 1 or 2
            && FfmpegSource.IsAvailable;
    }

    private void ExecutePlayCd(MediaItem track)
    {
        // The optical drive is held exclusively by the elevated rip helper during a
        // rip - don't try to play off it, and let the rip status own the play column.
        if (IsBusy)
        {
            UpdateMainStatus("Can't play the CD while it's being imported.");
            return;
        }

        SelectedItem = track;

        CurrentTrackLine1 = track.Title ?? "Unknown Track";
        CurrentTrackLine2 = !string.IsNullOrWhiteSpace(track.Artist)
            ? (string.IsNullOrWhiteSpace(track.Album) ? track.Artist : $"{track.Artist} \u2014 {track.Album}")
            : track.Album ?? "";
        CurrentAlbumArt = _cdCoverArt;

        PushNowPlaying(new NowPlayingMetadata(track.Title, track.Artist, track.Album, Duration: track.Duration, ArtBytes: _cdCoverArtBytes));

        var previousRadio = TakeRadioStream();
        var previousMedia = _currentMedia;
        var previousHandler = _currentMediaMetaHandler;
        _currentMediaMetaHandler = null;

        // Windows and Linux: the track's sectors, read from the drive by the engine.
        var disc = _engine is null ? null : CdSource.FromAddress(track.StreamUrl);
        if (disc is null)
        {
            // macOS: the track is an AIFF file of the mounted disc. It reads from the drive
            // at about the speed it plays, with seek overhead on top, and libvlc's default
            // file-caching (~300 ms) is not enough - the playback stalls between buffer
            // refills. 3 s headroom is comfortable.
            _currentMedia = new LibVLCSharp.Shared.Media(_vlc, track.StreamUrl!, LibVLCSharp.Shared.FromType.FromLocation);
            _currentMedia.AddOption(":file-caching=3000");
            _currentMedia.AddOption(":disc-caching=3000");
        }

        NewPlaybackEpoch();
        BeginPlayback();
        // CD track duration comes from the TOC, not libvlc - restore it
        // after BeginPlayback clears the LCD time labels so the total time
        // shows up immediately instead of waiting on MediaChanged.
        CurrentTrackDuration = track.Duration?.ToString(@"m\:ss") ?? "--:--";
        CurrentTrackDurationNumber = (long)(track.Duration?.TotalMilliseconds ?? 0);
        // When the total is known up front, seed the elapsed tile at 0:00 too so both
        // LCD labels populate immediately instead of the elapsed staying blank until
        // the first position tick.
        if (track.Duration.HasValue)
        {
            CurrentTrackTime = FormatHelper.FormatDurationCompact(0);
            CurrentTrackTimeNumber = 0;
        }
        if (disc is not null)
        {
            // VLC hands over: stop it quietly so its Stopped event doesn't repaint the UI
            // over the incoming track.
            _currentMedia = null;
            if (_player.State is VLCState.Opening or VLCState.Buffering or VLCState.Playing or VLCState.Paused)
            {
                _suppressStoppedLoadingClear = true;
                _ = ThreadPool.QueueUserWorkItem(_ => _player.Stop());
            }

            _engine!.Play(disc);
        }
        else if (!_player.Play(_currentMedia!))
        {
            // libvlc's Play returns false on a failed native start - a throw-less failure.
            _log.Error("libvlc Play returned false for {Title}", track.Title);
        }
        DeferDispose(previousMedia, previousHandler, previousRadio);

        ButtonPlayPauseIcon = ICON_PAUSE;
        ButtonPlayPausePadding = new Avalonia.Thickness(0);
        IsSeekEnabled = true;
        UpdateNavigationButtons();
    }

    public void DataGridRowDoubleClick()
    {
        if (SelectedItem == null)
        {
            return;
        }

        PlayItem(SelectedItem);
    }

    // Per-track volume adjustment (positive = boost quiet tracks, negative =
    // tame loud ones).  Combined with the global volume into a single
    // MasterVolume on the sink bus; LibVLC stays at 100 so the FFT analyzer
    // always sees the source's real amplitude.
    private double _perTrackMultiplier = 1.0;

    internal void CurrentVolumeChanged()
    {
        UpdateMasterVolume();
        Settings.Set("OrgZ.Volume", (int)CurrentVolume);
        // Deferred: a volume drag calls this per slider tick, and Save is a synchronous
        // whole-file write on the UI thread - dozens of disk writes per drag. The gain
        // change above is immediate; only the persistence trails.
        Settings.SaveDeferred();
    }

    private void UpdateMasterVolume()
    {
        var gain = (CurrentVolume / 100.0) * _perTrackMultiplier;
        _audioOutput.Bus.MasterVolume = (float)Math.Clamp(gain, 0.0, 1.0);
    }

    [RelayCommand]
    internal void MuteVolume()
    {
        if (CurrentVolume > 0)
        {
            _previousVolume = CurrentVolume;
            CurrentVolume = 0;
        }
        else
        {
            CurrentVolume = _previousVolume > 0 ? _previousVolume : 100;
        }

        CurrentVolumeChanged();
    }

    [RelayCommand]
    internal void MaxVolume()
    {
        CurrentVolume = 100;
        CurrentVolumeChanged();
    }

    internal void CurrentTrackTimeNumberPointerPressed()
    {
        isSeeking = true;
    }

    internal void CurrentTrackTimeNumberPointerReleased()
    {
        isSeeking = false;
        if (EngineActive)
        {
            _engine!.SeekMs(CurrentTrackTimeNumber);
            return;
        }
        _player.Time = CurrentTrackTimeNumber;
    }

    internal void PlayMusicItem(MediaItem? file)
    {
        EnsurePlaybackReady();

        // Accepts Music, downloaded Podcast, and Audiobook files -- all local
        // paths libvlc opens via FromType.FromPath; the only difference is
        // metadata routing handled downstream.
        if (_player == null || file == null || (file.Kind != MediaKind.Music && file.Kind != MediaKind.Podcast && file.Kind != MediaKind.Audiobook))
        {
            return;
        }
        _currentPodcastStream = null;

        // CD tracks use StreamUrl, regular music uses FilePath
        if (file.Source == "cdda")
        {
            PlayCdTrack(file);
            return;
        }

        // A mounted share's tracks have no FilePath at all - they play from the
        // sharing host over HTTP. Everything downstream (queue, LCD, per-track
        // options) is identical to a local file.
        if (PlayableLocation(file) is null)
        {
            return;
        }

        UI(() =>
        {
            // The user picked this track in this view, so this view is where "go to current song"
            // should return them - whether or not the queue below gets rebuilt. Setting it only on
            // the rebuild path left the origin pointing at wherever the queue happened to be built
            // last, so playing from Favorites and clicking the artwork took you to Music.
            _playbackOriginViewKey = SelectedSidebarItem?.ViewConfigKey;

            // Reuse the existing context only when the current view's filter
            // produces the same source list -- so a search that narrows the
            // visible tracks rebuilds the queue against the filtered set
            // (otherwise shuffle would pick from the wider pre-search list).
            // Play on in the order the list is shown - a header sort included.
            var shown = DisplayedItems;
            if (_playbackContext != null
                && _playbackContext.MatchesSource(shown)
                && _playbackContext.JumpTo(file))
            {
                OnPropertyChanged(nameof(PlaybackContextUpcoming));
                ExecutePlayMusic(file);
                return;
            }

            _playbackContext?.Release();
            _playbackContext = new PlaybackContext(shown, file, ShuffleMode == ShuffleMode.On, ShuffleByPreference) { RepeatMode = RepeatMode };
            OnPropertyChanged(nameof(PlaybackContextUpcoming));
            ExecutePlayMusic(file);
        });
    }

    /// <summary>
    /// iTunes "Sound Check": level playback loudness across tracks by applying each track's
    /// ReplayGain as a runtime gain on OrgZ's own sink bus. Because it's a live multiplier on the
    /// PCM - not a VLC media option, which OrgZ's audio tap bypasses - it takes effect immediately,
    /// including when the setting is toggled mid-track, and is deterministic. A local track with no
    /// measured gain yet is analyzed in the background; the instant its gain lands it's applied to
    /// the still-playing track and tagged so next play is precise. Radio/podcast streams carry no
    /// gain and play unmodified.
    /// </summary>
    private void SetupNormalization(MediaItem? item)
    {
        var enabled = Settings.Get("OrgZ.NormalizeVolume", false);
        _audioOutput.Bus.NormalizationGain = NormalizationGain(enabled, item?.ReplayGainTrackGainDb);

        if (enabled
            && item is { FilePath: { } path } && item.Kind is MediaKind.Music or MediaKind.Audiobook
            && item.Source?.StartsWith("device:", StringComparison.Ordinal) != true   // never rewrite a file on a synced device - those bytes belong to its own database
            && !item.HasReplayGain && File.Exists(path) && ResolveFfmpeg() is { } ffmpeg)
        {
            FireAndForget(Task.Run(async () =>
            {
                var gain = await ReplayGainService.ComputeAndTagAsync(path, ffmpeg);
                if (gain is { } g)
                {
                    UI(() =>
                    {
                        item.ReplayGainTrackGainDb = g;
                        FireAndForget(Task.Run(() => MediaCache.UpdateReplayGain(item.Id, g)), "replay-gain persist");
                        // Still playing this track (and Sound Check still on)? Apply its just-measured
                        // gain without waiting for a replay.
                        if (ReferenceEquals(CurrentPlayingItem, item))
                        {
                            _audioOutput.Bus.NormalizationGain = NormalizationGain(Settings.Get("OrgZ.NormalizeVolume", false), item.ReplayGainTrackGainDb);
                        }
                    });
                }
            }), "replay-gain measure");
        }
    }

    /// <summary>
    /// The linear playback-gain multiplier for a track under Sound Check: its ReplayGain converted
    /// from dB, capped at +6 dB of boost so a quiet track can't slam into clipping. Returns 1.0 when
    /// normalization is off or the track carries no measured gain (radio, or a file not yet analyzed).
    /// Pure, so the dB→linear conversion + cap are unit-testable.
    /// </summary>
    internal static float NormalizationGain(bool soundCheckEnabled, double? replayGainDb)
    {
        if (!soundCheckEnabled || replayGainDb is not { } db)
        {
            return 1f;
        }
        return (float)Math.Pow(10.0, Math.Min(db, 6.0) / 20.0);
    }

    private void ExecutePlayMusic(MediaItem file)
    {
        SelectedItem = file;

        // Don't dispose - Avalonia's ref-counted bitmap lifecycle handles cleanup.
        // Explicit Dispose() while a render pass is in flight causes ObjectDisposedException.
        // Device (iPod) tracks keep art in the iPod's ArtworkDB keyed by dbid - read it
        // natively there first, then fall back to any embedded picture in the file.
        byte[]? artBytes = null;
        if (file.Source?.StartsWith("device:") == true && file.Dbid is { } dbid && dbid != 0)
        {
            artBytes = IPodArtworkReader.LoadThumbnail(file.Source["device:".Length..], dbid);
        }

        // One TagLib open serves both the art and the engine's format probe below.
        (int SampleRate, int? BitDepth, int Channels)? probed = null;
        if (file.FilePath is { Length: > 0 } artPath)
        {
            var read = ArtworkSource.ReadArtAndProperties(artPath);
            artBytes ??= read.Art;
            probed = (read.SampleRate, read.BitDepth, read.Channels);
        }

        CurrentAlbumArt = artBytes != null ? ArtworkSource.BitmapFromBytes(artBytes) : null;

        PushNowPlaying(new NowPlayingMetadata(file.Title, file.Artist, file.Album, Duration: file.Duration, ArtUri: string.IsNullOrEmpty(file.FilePath) ? null : new Uri(file.FilePath).AbsoluteUri, ArtBytes: artBytes));

        var previousRadio = TakeRadioStream();
        var previousMedia = _currentMedia;
        var previousHandler = _currentMediaMetaHandler;
        _currentMediaMetaHandler = null;

        SetupNormalization(file);

        // Bit-perfect route: local FLAC decodes at native bit depth / sample
        // rate through the engine. A per-track equalizer preset works on the bus,
        // after either engine, so it does not decide the route.
        var useEngine = _engine != null
            && CanPlayThroughEngine(file);

        // The engine parses the decoder's raw output with the file's exact
        // bit depth / rate / channel count - guessing corrupts audio. Items
        // scanned before BitDepth existed take the numbers from the single read
        // above; if they can't be established, VLC keeps the track.
        if (useEngine && (file.BitDepth is null or 0 || file.SampleRate is null or 0 || file.AudioChannels is null or 0))
        {
            if (probed is { } p && p.SampleRate > 0)
            {
                file.SampleRate = p.SampleRate;
                file.BitDepth = p.BitDepth;
                file.AudioChannels = p.Channels;
            }
            else
            {
                useEngine = false;
            }
        }
        if (useEngine && (file.BitDepth is not (16 or 24 or 32) || file.SampleRate is null or 0 || file.AudioChannels is not (1 or 2)))
        {
            useEngine = false;
        }

        if (useEngine)
        {
            NewPlaybackEpoch();
            BeginPlayback(showLoading: false);
            _lastAudiobookSaveMs = 0;

            // VLC hands over: stop it quietly so its Stopped event doesn't
            // repaint the UI over the incoming track.
            _currentMedia = null;
            if (_player.State is VLCState.Opening or VLCState.Buffering or VLCState.Playing or VLCState.Paused)
            {
                _suppressStoppedLoadingClear = true;
                _ = ThreadPool.QueueUserWorkItem(_ => _player.Stop());
            }

            long resumeMs = file.Kind == MediaKind.Audiobook && file.Source == null && file.LastPositionMs > 10_000 ? file.LastPositionMs : 0;

            // The MediaChanged handler never fires on this path - set the LCD
            // and duration directly from the item's scanned metadata.
            IsSeekEnabled = true;
            _pendingDurationMs = file.Duration is { } dur && dur.TotalMilliseconds > 0 ? (long)dur.TotalMilliseconds : null;
            ApplyPendingDuration();
            CurrentTrackLine1 = file.Title ?? "Unknown Title";
            var engineArtist = file.Artist ?? "Unknown Artist";
            CurrentTrackLine2 = string.IsNullOrWhiteSpace(file.Album) ? engineArtist : $"{engineArtist} — {file.Album}";

            _engine!.Play(new FfmpegSource(file.FilePath!, file.SampleRate!.Value), resumeMs);
            UiShowPlaying();
            DeferDispose(previousMedia, previousHandler, previousRadio);
        }
        else
        {
            // A share's tracks live on another machine: open the HTTP location rather
            // than a path, and give libvlc real buffer headroom - a LAN hop is not a
            // disk read, and a busy host or a wifi dip must not stutter the track.
            var fromShare = Services.Sharing.ShareDiscovery.IsShareItem(file);
            if (fromShare)
            {
                _currentMedia = new Media(_vlc, file.StreamUrl!, FromType.FromLocation);
                _currentMedia.AddOption($":network-caching={StreamingBufferMs(1500)}");
            }
            else
            {
                _currentMedia = new Media(_vlc, file.FilePath!, FromType.FromPath);
            }

            // Local file - opens instantly, so skip the barber pole. A share has to
            // reach across the LAN first, so it earns one.
            var epoch = NewPlaybackEpoch();
            BeginPlayback(showLoading: fromShare);

            if (fromShare)
            {
                FireAndForget(LoadShareArtAsync(file, epoch), "share art fetch");
            }

            // Audiobooks resume where they left off - same applied-once-audio-starts machinery as
            // podcast resume. Skip a barely-started position (re-seeking to 0:04 is noise, not resume).
            if (file.Kind == MediaKind.Audiobook && file.Source == null && file.LastPositionMs > 10_000)
            {
                _pendingResumeMs = file.LastPositionMs;
            }
            _lastAudiobookSaveMs = 0;

            if (!_player.Play(_currentMedia))
            {
                _log.Error("libvlc Play returned false for {Title}", file.Title);
            }
            DeferDispose(previousMedia, previousHandler, previousRadio);
        }

        ApplyPerTrackOptions(file);

        file.LastPlayed = DateTime.UtcNow;
        file.PlayCount++;
        MediaCache.SetLastPlayed(file.Id, file.LastPlayed.Value);
        MediaCache.IncrementPlayCount(file.Id);
        RememberLastTrack(file);

        UpdateNavigationButtons();
    }

    /// <summary>
    /// Where a track's audio actually comes from: a local path, or a share's HTTP stream
    /// URL. Null means there's nothing to play - and a share track (no FilePath, StreamUrl
    /// set) reading as unplayable is exactly what made mounted shares silent.
    /// </summary>
    internal static string? PlayableLocation(MediaItem item)
    {
        var location = Services.Sharing.ShareDiscovery.IsShareItem(item) ? item.StreamUrl : item.FilePath;
        return string.IsNullOrEmpty(location) ? null : location;
    }

    /// <summary>Test seam: runs <paramref name="body"/> the way a playback switch runs, with the switch lock held.</summary>
    internal void DuringPlaybackSwitchForTests(Action body)
    {
        lock (_playbackSwitchLock)
        {
            body();
        }
    }

    /// <summary>
    /// Exposes the audio visualization source to the UI (mini-player VU,
    /// future shader/script visualizers).  The tap is permanently attached
    /// to <see cref="_player"/> so spectrum data flows whenever anything
    /// is playing - consumers just read whenever they need to render.
    /// </summary>
    internal OrgZ.Services.AudioVisualization.IAudioVisualizationSource AudioVisualization => _audioTap;

    /// <summary>
    /// Streams a podcast episode directly from its <c>enclosureUrl</c> without
    /// requiring a download or subscription. Records the play in
    /// <see cref="Services.Podcast.PodcastCache"/> so all listens - streamed or
    /// downloaded - show up in the history.
    /// </summary>
    /// <summary>
    /// Plays a podcast episode. Pass <paramref name="localPath"/> when the
    /// episode is downloaded; libvlc opens it as a local file. Without it,
    /// the episode's <c>EnclosureUrl</c> is streamed. Either way the same LCD
    /// metadata, OS now-playing payload, pause/resume logic, and listen
    /// tracking apply -- this is the single playback path for podcasts.
    /// </summary>
    /// <summary>
    /// Common pre-roll for every Play* path: clear LCD time labels, arm the
    /// fast loading indicator, and reset the audio-start tracker so the next
    /// PCM buffer libvlc delivers cleanly transitions out of the loading state.
    /// Music / Radio / Podcast / CD all call this before handing libvlc new
    /// Media, so the visual experience is identical across kinds.
    /// </summary>
    private void BeginPlayback(bool showLoading = true)
    {
        // Seed the time tiles at 0:00 rather than blanking them - the known total (music,
        // CD) or measured one (radio/podcast via MediaChanged) overwrites the total a beat
        // later, but the tiles never flash empty in between.
        CurrentTrackTime = FormatHelper.FormatDurationCompact(0);
        CurrentTrackDuration = FormatHelper.FormatDurationCompact(0);
        CurrentTrackTimeNumber = 0;
        CurrentTrackDurationNumber = 0;
        // The barber pole is only worth showing for high-latency sources - remote streams
        // (radio, streamed podcasts) and CD spin-up. Local files (library music, iPod tracks
        // over USB, downloaded podcasts) open effectively instantly, so the pole would just
        // flicker; those callers pass showLoading: false.
        IsPlaybackLoading = showLoading;
        // Clear any stale resume target; podcast playback re-sets it right after this.
        _pendingResumeMs = null;
        _audioTap?.ResetAudioStartTracking();
        // Whatever starts next owns the audio path - if the bit-perfect engine
        // was playing, it stops here (its own Play() re-arms it when it's the
        // one taking over).
        _engine?.Stop();
    }

    /// <summary>
    /// Defers disposal of a LibVLC <see cref="Media"/> that's just been replaced
    /// as <see cref="_currentMedia"/>.  The player's native transition from the
    /// old Media to the new one completes on a worker thread after
    /// <see cref="LibVLCSharp.Shared.MediaPlayer.Play(Media)"/> returns; disposing
    /// the old Media inline can race that transition and corrupt native state
    /// (manifests as <c>ExecutionEngineException</c> when the user mashes
    /// Next/Prev faster than the transitions can settle).  Posting the dispose
    /// to the UI dispatcher at Background priority lets the player claim its
    /// new ref and release the old one before we free the native handle.
    /// </summary>
    private void DeferDispose(Media? media, EventHandler<MediaMetaChangedEventArgs>? metaHandler = null, RadioStreamHandle? radio = null)
    {
        if (media == null && radio == null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            // Not under the playback-swap lock. The detach waits for a meta callback that is
            // running on libVLC's thread, and nothing may hold a lock across that wait. The
            // Media was replaced before this was posted, and the only reader of its native
            // handle (ApplyRadioMeta) runs on this same thread and skips a replaced Media,
            // so nothing reads the handle while it is freed.
            try
            {
                if (media != null)
                {
                    if (metaHandler != null)
                    {
                        media.MetaChanged -= metaHandler;
                    }
                    media.Dispose();
                }
            }
            catch
            {
                // Best-effort: the native handle may already be gone if a
                // previous deferred dispose got there first.
            }
            // The MediaInput outlives its Media: by the time the deferred media dispose has
            // run, VLC's input thread is done with our Read callback and the GCHandle can go.
            radio?.Dispose();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Takes the current Media out of use and hands it to the caller to free. From the
    /// moment this returns, a meta event for that Media finds it is not the current one
    /// and does not read it; a read that was under way has finished. The caller detaches
    /// and disposes outside the lock, because the detach waits for libVLC's thread.
    /// </summary>
    private (Media? Media, EventHandler<MediaMetaChangedEventArgs>? MetaHandler) RetireCurrentMedia()
    {
        lock (_playbackSwitchLock)
        {
            var retired = (_currentMedia, _currentMediaMetaHandler);
            _currentMedia = null;
            _currentMediaMetaHandler = null;
            return retired;
        }
    }

    private void ClearPlayback()
    {
        // Stopping supersedes any pending async playback (e.g. a podcast resolve or radio
        // connect in flight). Closing the radio session first unblocks VLC's reader (EOF)
        // so the Stop below never waits on a starved callback read.
        var radio = TakeRadioStream();
        NewPlaybackEpoch();
        _engine?.Stop();
        _playbackContext?.Release();
        _playbackContext = null;
        OnPropertyChanged(nameof(PlaybackContextUpcoming));

        // Stop libvlc before releasing the Media object - disposing Media alone
        // leaves the MediaPlayer pointing at a freed source AND keeps the
        // backing file handle open, which prevents EnsureCdDriveFree from
        // actually freeing the CD for ripping.
        _player.Stop();

        var (media, metaHandler) = RetireCurrentMedia();
        if (media != null)
        {
            if (metaHandler != null)
            {
                media.MetaChanged -= metaHandler;
            }
            media.Dispose();
        }
        // After the Media is gone, VLC is done with the callback input.
        radio?.Dispose();

        // Don't dispose - Avalonia's ref-counted bitmap lifecycle handles cleanup.
        // Explicit Dispose() while a render pass is in flight causes ObjectDisposedException.
        CurrentAlbumArt = null;
        _radioTrackArtActive = false;
        CurrentTrackLine1 = string.Empty;
        CurrentTrackLine2 = string.Empty;
        CurrentTrackTime = "";
        CurrentTrackDuration = "";
        CurrentTrackTimeNumber = 0;
        CurrentTrackDurationNumber = 0;

        ButtonPlayPauseIcon = ICON_PLAY;
        ButtonPlayPausePadding = ICON_PLAY_PADDING;

#if WINDOWS
        _thumbBarService?.SetPlayingState(false);
#endif
        _nowPlaying?.SetPlaybackStatus("Stopped");

        UpdateNavigationButtons();
    }

    internal void Play()
    {
        UI(() =>
        {
            if (EngineActive)
            {
                _engine!.Resume();
                UiShowPlaying();
                return;
            }
            _player?.Play();
        });
    }

    internal void Pause()
    {
        UI(() =>
        {
            if (EngineActive)
            {
                _engine!.Pause();
                UiShowPaused();
                return;
            }
            _player?.Pause();
        });
    }

    internal void Stop()
    {
        if (EngineActive)
        {
            _engine!.Stop();
            UI(UiShowStopped);
            return;
        }
        _ = ThreadPool.QueueUserWorkItem(_ => _player?.Stop());
    }

    // -- Shared playback handlers ---------------------------------------
    // One body for both engines: libvlc events and the playback engine's events
    // funnel here so end-of-track chaining, resume persistence, Now Playing
    // pivots, and per-track stop times behave identically on either path.

    private long _lastMacNowPlayingPushMs = long.MinValue;

    private void HandlePlaybackEnded()
    {
        // A finished audiobook starts from the top next time - clear its resume point (the
        // throttle only gets within ~5s of the end; this is the authoritative reset).
        if (CurrentPlayingItem is { Kind: MediaKind.Audiobook, Source: null } finishedBook)
        {
            finishedBook.LastPositionMs = 0;
            var finishedId = finishedBook.Id;
            FireAndForget(Task.Run(() => MediaCache.UpdatePlaybackPosition(finishedId, 0)), "audiobook finish reset");
        }

        if (CurrentStation != null)
        {
            ClearPlayback();
            UpdateMainStatus("Stream ended");
            return;
        }

        // Settings > Playback > Auto-advance: off means a finished track ends the
        // session rather than walking the queue.
        if (!Settings.Get("OrgZ.AutoAdvance", true))
        {
            ClearPlayback();
            UpdateMainStatus("Finished");
            return;
        }

        if (_playbackContext != null && _playbackContext.HasNext)
        {
            var next = _playbackContext.MoveNext()!;
            ExecutePlayItem(next);
            return;
        }

        ClearPlayback();
        UpdateMainStatus("Finished");
    }

    private void HandlePlaybackTime(long timeMs, long lengthMs)
    {
        // Show what the LISTENER hears, not what the decoder has read.
        //
        // They are the same thing until the only speaker in use is a distant one: AirPlay
        // hands a receiver its audio a couple of seconds before it plays, so with no local
        // output selected the decoder's clock runs ahead of the room. The bus answers null
        // whenever a local output is in the mix, which is when there is nothing to correct.
        if (_audioOutput.Bus.ListenerPosition is { } audible)
        {
            timeMs = (long)audible.TotalMilliseconds;
        }

        CurrentTrackTime = FormatHelper.FormatDurationCompact(timeMs);
        if (!isSeeking)
        {
            CurrentTrackTimeNumber = timeMs;
        }

        // Persist the podcast resume position, throttled to ~5s of movement (also
        // catches seeks). Runs off the UI thread; UpdateListenPosition opens its own
        // connection, so it's safe.
        if (_currentPodcastStream is { } ps && timeMs > 0 && Math.Abs(timeMs - _lastPodcastSaveMs) >= 5000)
        {
            _lastPodcastSaveMs = timeMs;
            var episodeId = ps.Episode.Id;
            var posMs = timeMs;
            var completed = lengthMs > 0 && posMs >= lengthMs - 15000;
            FireAndForget(Task.Run(() => Services.Podcast.PodcastCache.UpdateListenPosition(episodeId, posMs, completed)), "podcast position persist");
        }

        // Audiobook resume position, same ~5s throttle (Math.Abs also catches seeks). Within
        // the last 15s counts as finished - the resume point resets so the next play starts
        // from the top instead of the credits.
        if (CurrentPlayingItem is { Kind: MediaKind.Audiobook, Source: null } book && timeMs > 0 && Math.Abs(timeMs - _lastAudiobookSaveMs) >= 5000)
        {
            _lastAudiobookSaveMs = timeMs;
            var pos = lengthMs > 0 && timeMs >= lengthMs - 15000 ? 0 : timeMs;
            book.LastPositionMs = pos;
            var bookId = book.Id;
            FireAndForget(Task.Run(() => MediaCache.UpdatePlaybackPosition(bookId, pos)), "audiobook position persist");
        }

        // Push pivots to macOS Now Playing: the very first TimeChanged (so
        // the widget locks onto the playback clock instead of extrapolating
        // from 0), every 5 s as a re-sync against any drift, and on a rewind
        // (track change → time resets to 0). The widget extrapolates
        // smoothly between pivots at rate=1, which matches OrgZ's display
        // much better than flooding macOS with 4 Hz updates - the widget
        // appeared to coalesce / lag those, ending up several seconds behind.
        if (_nowPlaying is not null)
        {
            bool firstPush = _lastMacNowPlayingPushMs == long.MinValue;
            bool rewound = timeMs < _lastMacNowPlayingPushMs;
            bool resyncDue = timeMs - _lastMacNowPlayingPushMs >= 5000;
            if (firstPush || rewound || resyncDue)
            {
                _lastMacNowPlayingPushMs = timeMs;
                _nowPlaying.SetPlaybackPosition(TimeSpan.FromMilliseconds(timeMs), 1.0);
            }
        }

        // Stop time check for per-track options
        var playing = CurrentPlayingItem;
        if (playing is { UseStopTime: true, StopTime: not null })
        {
            if (timeMs >= (long)playing.StopTime.Value.TotalMilliseconds)
            {
                // The stop point ends the track; OrgZ.AutoAdvance decides whether the
                // queue continues, same as a natural end.
                if (Settings.Get("OrgZ.AutoAdvance", true))
                {
                    ButtonNextTrack();
                }
                else
                {
                    Stop();
                    ClearPlayback();
                    UpdateMainStatus("Finished");
                }
            }
        }
    }

    private void UiShowPlaying()
    {
        // A track change that started from a paused state stays paused. Both engines funnel their
        // "now playing" transition through here, so this covers libvlc and the FLAC path alike.
        if (_pauseWhenNextTrackStarts)
        {
            _pauseWhenNextTrackStarts = false;
            Pause();
            return;
        }

        // The only output was lost while a track change was already in flight, so the pause
        // landed on the track that was ending. Pause the one that just started.
        if (_lostOutputAwaitingPause != null)
        {
            if (IsLiveRadioPlaying)
            {
                Stop();
            }
            else
            {
                Pause();
            }
            return;
        }

        ButtonPlayPauseIcon = ICON_PAUSE;
        ButtonPlayPausePadding = ICON_PAUSE_PADDING;

#if WINDOWS
        _thumbBarService?.SetPlayingState(true);
#endif
        _nowPlaying?.SetPlaybackStatus("Playing");

        UpdateMainStatus("Playing");
    }

    private void UiShowPaused()
    {
        ButtonPlayPauseIcon = ICON_PLAY;
        ButtonPlayPausePadding = ICON_PLAY_PADDING;

#if WINDOWS
        _thumbBarService?.SetPlayingState(false);
#endif
        _nowPlaying?.SetPlaybackStatus("Paused");

        UpdateMainStatus("Paused");
        SwitchToDefaultOutputAfterLoss();
    }

    private void UiShowStopped()
    {
        IsPlaybackLoading = false;
        ButtonPlayPauseIcon = ICON_PLAY;
        ButtonPlayPausePadding = ICON_PLAY_PADDING;

#if WINDOWS
        _thumbBarService?.SetPlayingState(false);
#endif
        _nowPlaying?.SetPlaybackStatus("Stopped");

        UpdateMainStatus("Stopped");
        SwitchToDefaultOutputAfterLoss();
    }

    private void ApplyPerTrackOptions(MediaItem item)
    {
        // Per-track volume adjustment goes into the sink-bus master volume,
        // not LibVLC - keeping LibVLC at 100 means the FFT analyzer always
        // sees the source track's real amplitude regardless of playback gain.
        _perTrackMultiplier = 1.0 + (item.VolumeAdjustment / 100.0);
        UpdateMasterVolume();

        // Equalizer preset. It is a setting of the bus, so it holds for whichever engine
        // plays the track. A name no preset has (a hand-edited database) plays with none.
        var equalizer = Services.AudioOutput.EqualizerPresets.ByName(item.EqPreset);
        if (equalizer is null && !string.IsNullOrEmpty(item.EqPreset))
        {
            // Get Info still says "EQ: Rock" - the user must at least be able to grep why it's flat.
            _log.Warning("Per-track EQ preset '{Preset}' is not a known preset", item.EqPreset);
        }
        _audioOutput.Bus.Equalizer = equalizer;

        // Start time: seek after a brief delay to let playback begin
        if (item.UseStartTime && item.StartTime.HasValue)
        {
            // Snapshot the engine: it can be torn down during the 100 ms delay, and the old
            // null-forgiving deref was an NRE inside a discarded task.
            var engine = _engine;
            FireAndForget(Task.Run(async () =>
            {
                await Task.Delay(100);
                if (EngineActive)
                {
                    engine?.SeekMs((long)item.StartTime.Value.TotalMilliseconds);
                }
                else if (_player.IsPlaying)
                {
                    _player.Time = (long)item.StartTime.Value.TotalMilliseconds;
                }
            }), "start-time seek");
        }
    }
}
