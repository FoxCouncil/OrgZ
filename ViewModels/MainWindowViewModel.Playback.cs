// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using OrgZ.Services.Audiobooks;
using OrgZ.Services.AudioOutput;
using OrgZ.Services.DeviceHelper;
using System.Net.Http;
using Serilog;

namespace OrgZ.ViewModels;

/// <summary>Playback: the engines, the transport, the display state of the player, and local file and disc playback.</summary>
internal partial class MainWindowViewModel : ObservableObject, IDisposable
{
    // Audio pipeline:
    //   a source (file, address, radio stream, disc) → PcmPlaybackEngine → AudioSinkBus → sinks
    //                                                                   ↘ AudioTap → AudioAnalyzer (FFT)
    // The engine decodes with an ffmpeg process (a disc is read by OrgZ itself) and hands
    // PCM to the sink bus, which fans it out to every user-selected output device (waveOut
    // on Windows, CoreAudio on macOS, PulseAudio on Linux, AirPlay over LAN) with
    // per-device volume control.  The tap sees the same PCM; its analyzer drives the VU meter.
    internal readonly OrgZ.Services.AudioOutput.AudioOutputManager _audioOutput = new();

    // The tap and the engine are null in headless/screenshot mode (InitializePlayback is
    // skipped) unless a test asks for playback; every path that plays checks the engine first.
    private OrgZ.Services.AudioVisualization.AudioTap _audioTap = null!;

    private PcmPlaybackEngine? _engine;

    /// <summary>True while the engine has something loaded (playing or paused).</summary>
    private bool EngineActive => _engine?.IsActive == true;

    // What the engine was last given. A stop leaves it loaded, so Play starts it again from
    // the top; ClearPlayback unloads it. Each engine event names its source, and an event
    // of any other source is of a playback that was replaced: it is dropped.
    private PlaybackSource? _loadedSource;

    // The item whose volume, Sound Check gain and equalizer preset the loaded source plays
    // with. Null for a podcast episode from a feed, which has none of them.
    private MediaItem? _soundItem;

    /// <summary>
    /// What the engine was told to go on with, with no gap, after the loaded source. The
    /// source is null when the item has no location that can be played.
    /// </summary>
    private sealed record NextUp(MediaItem Item, string? Location, long StartMs, PlaybackSource? Source);

    private NextUp? _nextUp;

    // Monotonic playback "epoch". Bumped at the start of every playback (and on stop) so
    // in-flight async work for a superseded playback - chiefly a streamed podcast's redirect
    // resolve - can detect it's stale and bail instead of yanking the user off whatever they
    // started in the meantime. Read/written on the UI thread only.
    private int _playbackEpoch;

    // A throttle on how often the live position of a podcast episode is saved.
    private long _lastPodcastSaveMs;

    // The same for an audiobook.
    private long _lastAudiobookSaveMs;

    private int NewPlaybackEpoch() => ++_playbackEpoch;

    /// <summary>
    /// The length of what is starting: from the library or a feed when playback begins, then
    /// from the decoder when it has measured it. Held back from the LCD until the first
    /// audio buffer reaches the tap. The AudioStarted handler writes this into
    /// <see cref="CurrentTrackDuration"/> at the moment the loading indicator
    /// clears, so time labels stay blank during the load.
    /// </summary>
    private long? _pendingDurationMs;

    /// <summary>
    /// Promotes <see cref="_pendingDurationMs"/> to the LCD if it's set AND
    /// playback has actually started. Whoever sets the length and AudioStarted
    /// both funnel through here -- the race between them doesn't matter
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
    /// Streaming Buffer Size (Settings > Playback) as milliseconds of sound decoded ahead of the output.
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
    /// this first, so bringing the engine and the outputs up behind the window can't turn
    /// into a null-reference race.
    ///
    /// In practice it returns instantly: the engine is ready long before a user has found
    /// a track to double-click.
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
        InitializeEngine();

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
    /// The engine and the tap, and what the window does when the engine reports. No output
    /// device and no OS integration here: those are <see cref="InitializePlayback"/>'s.
    /// </summary>
    private void InitializeEngine()
    {
        // The tap sits between the engine and the outputs' volume: volume is applied only in
        // the sink bus (MasterVolume) and per sink, after the tap, so the FFT analyzer and
        // the VU meter see the source's real amplitude whatever the volume slider says.
        _audioTap = new OrgZ.Services.AudioVisualization.AudioTap(_audioOutput.Bus);

        var engine = new PcmPlaybackEngine(_audioOutput.Bus, _audioTap);
        engine.TimeChanged += (source, ms) => UI(() =>
        {
            if (ReferenceEquals(source, _loadedSource))
            {
                HandlePlaybackTime(ms, CurrentTrackDurationNumber);
                UpdateNextUp();
            }
        });
        engine.NextStarted += (ended, started) => UI(() =>
        {
            if (ReferenceEquals(ended, _loadedSource))
            {
                HandleNextStarted(started);
            }
        });
        engine.EndReached += source => UI(() =>
        {
            if (ReferenceEquals(source, _loadedSource))
            {
                HandlePlaybackEnded();
            }
        });
        engine.EncounteredError += (source, message) => UI(() =>
        {
            if (ReferenceEquals(source, _loadedSource))
            {
                HandlePlaybackError(message);
            }
        });
        engine.DurationKnown += (source, ms, isEstimate) => UI(() =>
        {
            if (ReferenceEquals(source, _loadedSource))
            {
                HandleMeasuredDuration(ms, isEstimate);
            }
        });
        _engine = engine;

        // First-audio signal: the engine is "playing" from the moment it is given a source,
        // which is well before any PCM has reached the tap (a decoder start, a network
        // connect, a disc that spins up). Hook the audio path itself so the loading-state
        // indicator and the empty LCD time labels persist until sound is genuinely flowing.
        _audioTap.AudioStarted += () => UI(() =>
        {
            IsPlaybackLoading = false;
            ApplyPendingDuration();
        });
    }

    /// <summary>Test seam: gives a headless window the engine and the tap. It gets no output device; a test adds its own to the bus.</summary>
    internal void EnablePlaybackForTests()
    {
        if (_engine is null)
        {
            InitializeEngine();
        }
    }

    /// <summary>
    /// The engine could not open the source, or the source broke off. Decode failures come
    /// back asynchronously, so without this a bad source (a dead CDN, a codec the decoder
    /// does not know, a file that is gone) failed silently - the UI just sat there.
    /// </summary>
    private void HandlePlaybackError(string message)
    {
        IsPlaybackLoading = false;

        // Nobody reads the station's sound any more; its connection would stay open.
        CloseRadioStream();
        _log.Warning("Playback engine error: {Message}", message);
        UpdateMainStatus(FfmpegSource.IsAvailable
            ? "Couldn't play this — the media source couldn't be opened."
            : "Couldn't play this — the ffmpeg decoder was not found.");
    }

    /// <summary>
    /// The decoder measured how long the sound is. That measure replaces the length the
    /// library or a feed gave: a feed's number is often wrong, and the seek bar and the
    /// "finished" rule both follow the total. A length the decoder only worked out from
    /// the bit rate is a guess, and gives way to a length that is already known.
    /// </summary>
    private void HandleMeasuredDuration(long ms, bool isEstimate)
    {
        if (CurrentStation != null && _currentPodcastStream == null)
        {
            return;
        }

        if (isEstimate && (_pendingDurationMs > 0 || CurrentTrackDurationNumber > 0))
        {
            return;
        }

        _pendingDurationMs = ms;
        ApplyPendingDuration();
    }

    /// <summary>
    /// Hands a source to the engine and shows the playing state. <see cref="BeginPlayback"/>
    /// has run before this: what played is stopped and the time tiles are reset.
    /// </summary>
    private void StartEngine(PlaybackSource source, MediaItem? item, long startMs = 0)
    {
        SetLoaded(source, item);
        _engine!.Play(source, startMs, SoundOf(item));
        UiShowPlaying();
        UpdateNextUp();
    }

    /// <summary>
    /// The same for a source the engine went on to by itself. It plays already (or is
    /// paused, when the pause came just after the change), and nothing about it is touched
    /// but what was set for the item since the engine was told.
    /// </summary>
    private void TakeOverStarted(PlaybackSource source, MediaItem item)
    {
        SetLoaded(source, item);
        UpdateSound();
        if (!IsPausedNow)
        {
            UiShowPlaying();
        }
        UpdateNextUp();
    }

    private void SetLoaded(PlaybackSource source, MediaItem? item)
    {
        _loadedSource = source;
        _soundItem = item;
        _nextUp = null;
        WarnOfUnknownPreset(item);
    }

    /// <summary>
    /// The item that follows the one that plays with no gap, or null for none: the end of
    /// the queue, Auto-advance off, a stream, or a disc track while the drive is busy.
    /// </summary>
    private MediaItem? NextWithNoGap()
    {
        if (CurrentStation != null || _currentPodcastStream != null || !Settings.Get("OrgZ.AutoAdvance", true))
        {
            return null;
        }

        return _playbackContext?.PeekNext() is { } next && next.Kind != MediaKind.Radio && !(next.Source == "cdda" && IsBusy) ? next : null;
    }

    /// <summary>
    /// Keeps the engine's idea of what follows the same as the queue's. It runs when a
    /// source starts and at each report of the position, four times a second. So nothing
    /// that changes the queue, its order, the ticks, a track's options or the settings has
    /// to know about this. What changes in the last moment before the engine goes on is
    /// seen in <see cref="HandleNextStarted"/>.
    /// </summary>
    private void UpdateNextUp()
    {
        if (_engine is not { IsActive: true } engine || _loadedSource is not { } loaded)
        {
            return;
        }

        if (NextWithNoGap() is not { } item)
        {
            if (_nextUp is not null && engine.SetNext(loaded, null))
            {
                _nextUp = null;
            }
            return;
        }

        // A book that follows itself (repeat) starts from its top: its saved place is the
        // one that is being listened to now, and the end of the book clears it.
        var startMs = item.Kind == MediaKind.Audiobook && ReferenceEquals(item, CurrentPlayingItem) ? OwnStartMs(item) : StartPositionMs(item);
        var location = LocationOf(item);

        if (_nextUp is { } told && ReferenceEquals(told.Item, item) && told.Location == location && told.StartMs == startMs)
        {
            if (told.Source is { } source)
            {
                engine.SetSound(source, SoundOf(item));
            }
            return;
        }

        var next = new NextUp(item, location, startMs, SourceOf(item));
        if (engine.SetNext(loaded, next.Source, startMs, SoundOf(item)))
        {
            _nextUp = next;
        }
    }

    /// <summary>
    /// The engine went on to the next track with no gap, and the outputs have played out the
    /// old one: the window follows. When the queue changed after the engine had gone on,
    /// what plays now is not what follows any more; then this is the plain end of a track,
    /// and the queue as it is now says what happens.
    /// </summary>
    private void HandleNextStarted(PlaybackSource started)
    {
        // Something else was started, or playback was stopped, before this could be handled.
        if (!ReferenceEquals(_engine?.Source, started))
        {
            return;
        }

        if (_nextUp is not { } next || !ReferenceEquals(next.Source, started) || !ReferenceEquals(NextWithNoGap(), next.Item))
        {
            HandlePlaybackEnded();
            return;
        }

        FinishAudiobook();
        _playbackContext!.MoveNext();
        ExecutePlayItem(next.Item, started);
    }

    /// <summary>
    /// Where a file starts: an audiobook where the listener left it (a position of a few
    /// seconds is noise, not a place to go back to), else the track's own start time when
    /// Get Info gave it one.
    /// </summary>
    internal static long StartPositionMs(MediaItem item)
    {
        if (item.Kind == MediaKind.Audiobook && item.Source == null && item.LastPositionMs > 10_000)
        {
            return item.LastPositionMs;
        }

        return OwnStartMs(item);
    }

    /// <summary>The start time Get Info gave the track, or its top.</summary>
    private static long OwnStartMs(MediaItem item)
        => item.UseStartTime && item.StartTime is { } start ? Math.Max(0, (long)start.TotalMilliseconds) : 0;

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
        if (CurrentPlayingItem != null && EngineActive)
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
    /// Whether playback is loaded but paused. Skipping tracks while paused has to LAND paused -
    /// stepping through a queue looking for something shouldn't start blasting audio.
    /// </summary>
    private bool IsPausedNow => _engine?.IsPaused == true;

    /// <summary>
    /// Set when a track change is initiated from a paused state; consumed by
    /// <see cref="UiShowPlaying"/>, which pauses the newly started track.
    ///
    /// It pauses on the "playing" transition rather than before starting, because the engine
    /// cannot load a track without starting it - and that transition comes when the engine has
    /// the source but before audio reaches the tap, so nothing is actually heard.
    /// </summary>
    private bool _pauseWhenNextTrackStarts;

    [RelayCommand]
    public void ButtonPlayPause()
    {
        EnsurePlaybackReady();
        UI(() =>
        {
            if (_engine is not { } engine)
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
                if (engine.IsActive)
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
            if (engine.IsPlaying)
            {
                Pause();
                return;
            }

            // Paused or stopped with a track still loaded - resume / restart it.
            if (engine.IsPaused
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
        // Nothing follows at the end of the list, and when every track that is left is unticked.
        if (_playbackContext?.MoveNext() is not { } next)
        {
            return;
        }

        _pauseWhenNextTrackStarts = IsPausedNow;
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

    /// <summary>
    /// Plays an item. <paramref name="started"/> is its source when the engine plays it
    /// already (<see cref="HandleNextStarted"/>): the window then does everything it does
    /// for a start, except for stopping and starting the engine.
    /// </summary>
    private void ExecutePlayItem(MediaItem item, PlaybackSource? started = null)
    {
        // CD tracks are MediaKind.Music but use StreamUrl instead of FilePath
        if (item.Source == "cdda")
        {
            ExecutePlayCd(item, started);
            return;
        }

        // Device tracks (iPod/Rockbox) are MediaKind.Music with Source="device:{mountPath}"
        if (item.Source?.StartsWith("device:") == true)
        {
            ExecutePlayDeviceTrack(item, started);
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
                ExecutePlayMusic(item, started);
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
    private void ExecutePlayDeviceTrack(MediaItem item, PlaybackSource? started = null)
    {
        ExecutePlayMusic(item, started);
    }

    /// <summary>What <see cref="SourceOf"/> opens: the address of a disc track, or where any other track is.</summary>
    private static string? LocationOf(MediaItem item) => item.Source == "cdda" ? item.StreamUrl : PlayableLocation(item);

    /// <summary>
    /// The source that plays a library, device, share or disc track, or null when the item
    /// has no location that can be played. A source is played once, so each call makes one.
    /// </summary>
    private static PlaybackSource? SourceOf(MediaItem item)
    {
        if (LocationOf(item) is not { } location)
        {
            return null;
        }

        try
        {
            if (item.Source == "cdda")
            {
                // Windows and Linux: the track's sectors, read from the drive by the engine.
                // macOS: the track is an AIFF file of the mounted disc. Either way the sound
                // comes off the disc at about the speed it plays, with seeks on top, so it is
                // read a few seconds ahead: without that the playback stalls between refills.
                if (CdSource.FromAddress(location) is { } disc)
                {
                    return disc;
                }

                return Uri.TryCreate(location, UriKind.Absolute, out var discFile) && discFile.IsFile
                    ? FfmpegSource.ForFile(discFile.LocalPath, readAheadMs: CdSource.ReadAhead)
                    : null;
            }

            // A share's tracks live on another machine: the decoder opens the HTTP location
            // rather than a path, and keeps real read-ahead - a LAN hop is not a disk read, and
            // a busy host or a wifi dip must not stutter the track.
            return Services.Sharing.ShareDiscovery.IsShareItem(item)
                ? FfmpegSource.ForAddress(location, (int)StreamingBufferMs(1500))
                : FfmpegSource.ForFile(location);
        }
        catch (ArgumentException)
        {
            // A share that gave something other than a web address.
            return null;
        }
    }

    private void ExecutePlayCd(MediaItem track, PlaybackSource? started = null)
    {
        // The optical drive is held exclusively by the elevated rip helper during a
        // rip - don't try to play off it, and let the rip status own the play column.
        if (IsBusy && started is null)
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

        var disc = started ?? SourceOf(track);
        if (disc is null || _engine is null)
        {
            _log.Error("The CD track {Title} has no address that can be played: {Address}", track.Title, track.StreamUrl);
            return;
        }

        NewPlaybackEpoch();
        if (started is null)
        {
            BeginPlayback();
        }
        else
        {
            ResetTimeTiles();
        }

        // CD track duration comes from the TOC, not the decoder - restore it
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

        if (started is null)
        {
            StartEngine(disc, track);
        }
        else
        {
            TakeOverStarted(started, track);
        }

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
        _audioOutput.Bus.MasterVolume = CurrentVolume / 100f;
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
        _engine?.SeekMs(CurrentTrackTimeNumber);
    }

    internal void PlayMusicItem(MediaItem? file)
    {
        EnsurePlaybackReady();

        // Accepts Music, downloaded Podcast, and Audiobook files -- all local
        // paths the decoder opens as files; the only difference is
        // metadata routing handled downstream.
        if (_engine == null || file == null || (file.Kind != MediaKind.Music && file.Kind != MediaKind.Podcast && file.Kind != MediaKind.Audiobook))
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
    /// How an item is to sound: its volume adjustment (positive = boost quiet tracks,
    /// negative = tame loud ones), its Sound Check gain and its equalizer preset. The engine
    /// puts this on the sink bus, after the tap, so the level meter always sees the source's
    /// real amplitude. A feed's podcast episode (null) plays as it is.
    /// </summary>
    private static TrackSound SoundOf(MediaItem? item)
    {
        if (item is null)
        {
            return TrackSound.Plain;
        }

        return new TrackSound(
            1f + (item.VolumeAdjustment / 100f),
            NormalizationGain(Settings.Get("OrgZ.NormalizeVolume", false), item.ReplayGainTrackGainDb),
            Services.AudioOutput.EqualizerPresets.ByName(item.EqPreset));
    }

    /// <summary>Something that <see cref="SoundOf"/> reads changed while the track plays: the listener hears it at once.</summary>
    private void UpdateSound()
    {
        if (_loadedSource is { } source)
        {
            _engine?.SetSound(source, SoundOf(_soundItem));
        }
    }

    /// <summary>Sound Check may have been turned on or off in Settings: the track that plays follows at once, and is measured first when it has no gain yet.</summary>
    internal void ApplySoundSettings()
    {
        UpdateSound();
        MeasureMissingGain(_soundItem);
    }

    /// <summary>
    /// An equalizer preset that no preset has the name of (a hand-edited database) plays with
    /// none. Get Info still says "EQ: Rock" - the user must at least be able to grep why it's flat.
    /// </summary>
    private static void WarnOfUnknownPreset(MediaItem? item)
    {
        if (!string.IsNullOrEmpty(item?.EqPreset) && Services.AudioOutput.EqualizerPresets.ByName(item.EqPreset) is null)
        {
            _log.Warning("Per-track EQ preset '{Preset}' is not a known preset", item.EqPreset);
        }
    }

    /// <summary>
    /// iTunes "Sound Check": level playback loudness across tracks by applying each track's
    /// ReplayGain as a runtime gain on OrgZ's own sink bus (<see cref="SoundOf"/>). Because
    /// it's a live multiplier on the PCM it takes effect immediately, including when the
    /// setting is toggled mid-track, and is deterministic.
    ///
    /// A local track with no measured gain yet is analyzed here, in the background; the
    /// instant its gain lands it's applied to the still-playing track and tagged so next play
    /// is precise. Radio/podcast streams carry no gain and play unmodified.
    /// </summary>
    private void MeasureMissingGain(MediaItem? item)
    {
        if (Settings.Get("OrgZ.NormalizeVolume", false)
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
                        UpdateSound();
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

    private void ExecutePlayMusic(MediaItem file, PlaybackSource? started = null)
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

        if (file.FilePath is { Length: > 0 } artPath)
        {
            artBytes ??= ArtworkSource.ReadArtAndProperties(artPath).Art;
        }

        CurrentAlbumArt = artBytes != null ? ArtworkSource.BitmapFromBytes(artBytes) : null;

        PushNowPlaying(new NowPlayingMetadata(file.Title, file.Artist, file.Album, Duration: file.Duration, ArtUri: string.IsNullOrEmpty(file.FilePath) ? null : new Uri(file.FilePath).AbsoluteUri, ArtBytes: artBytes));

        MeasureMissingGain(file);

        var fromShare = Services.Sharing.ShareDiscovery.IsShareItem(file);
        if ((started ?? SourceOf(file)) is not { } source)
        {
            _log.Warning("Not a location that can be played for {Title}", file.Title);
            UpdateMainStatus("Couldn't play this — the media source couldn't be opened.");
            return;
        }

        // Local file - opens instantly, so skip the barber pole. A share has to
        // reach across the LAN first, so it earns one.
        var epoch = NewPlaybackEpoch();
        if (started is null)
        {
            BeginPlayback(showLoading: fromShare);
        }
        else
        {
            ResetTimeTiles();
        }

        if (fromShare)
        {
            FireAndForget(LoadShareArtAsync(file, epoch), "share art fetch");
        }

        _lastAudiobookSaveMs = 0;

        // The LCD and the total come from the item's own metadata (populated by the scan,
        // or by a share's catalogue). The decoder's measure of the length replaces the
        // total when it comes: see HandleMeasuredDuration.
        IsSeekEnabled = true;
        _pendingDurationMs = file.Duration is { } dur && dur.TotalMilliseconds > 0 ? (long)dur.TotalMilliseconds : null;
        ApplyPendingDuration();
        CurrentTrackLine1 = file.Title ?? "Unknown Title";
        var artist = file.Artist ?? "Unknown Artist";
        var line2 = string.IsNullOrWhiteSpace(file.Album) ? artist : $"{artist} \u2014 {file.Album}";

        // A track of a connected device says which device it plays from.
        if (file.Source?.StartsWith("device:") == true)
        {
            var mountPath = file.Source["device:".Length..];
            var deviceLabel = _connectedDevices.TryGetValue(mountPath, out var dev) ? dev.Name : mountPath.TrimEnd('\\', '/');
            line2 = $"{line2} ({deviceLabel})";
        }
        CurrentTrackLine2 = line2;

        if (started is null)
        {
            // An audiobook goes on where the listener left it; a track with a start time starts there.
            StartEngine(source, file, StartPositionMs(file));
        }
        else
        {
            TakeOverStarted(started, file);
        }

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

    /// <summary>
    /// Exposes the audio visualization source to the UI (mini-player VU,
    /// future shader/script visualizers).  The engine feeds the tap whatever
    /// it plays, so spectrum data flows whenever anything is playing -
    /// consumers just read whenever they need to render.
    /// </summary>
    internal OrgZ.Services.AudioVisualization.IAudioVisualizationSource AudioVisualization => _audioTap;

    /// <summary>
    /// Common pre-roll for every Play* path: stop what plays, clear LCD time labels, arm
    /// the fast loading indicator, and reset the audio-start tracker so the next PCM buffer
    /// cleanly transitions out of the loading state. Music / Radio / Podcast / CD all call
    /// this before they hand the engine a new source, so the visual experience is identical
    /// across kinds - and the old audio stops at the click, not when the new source is
    /// ready: a station connect or a podcast's redirect chain can take seconds, and the
    /// barber pole runs across all of it.
    /// </summary>
    private void BeginPlayback(bool showLoading = true)
    {
        ResetTimeTiles();

        // The barber pole is only worth showing for high-latency sources - remote streams
        // (radio, streamed podcasts) and CD spin-up. Local files (library music, iPod tracks
        // over USB, downloaded podcasts) open effectively instantly, so the pole would just
        // flicker; those callers pass showLoading: false.
        IsPlaybackLoading = showLoading;
        _audioTap?.ResetAudioStartTracking();
        // Whatever starts next owns the audio path. The engine stops first and the station's
        // connection closes after it: the other way round, the end of the station's bytes
        // would reach the decoder and be told as the end of a stream.
        _engine?.Stop();
        CloseRadioStream();
    }

    /// <summary>
    /// Seeds the time tiles at 0:00 rather than blanking them - the known total (music, CD)
    /// or the decoder's measured one overwrites the total a beat later, but the tiles never
    /// flash empty in between.
    /// </summary>
    private void ResetTimeTiles()
    {
        CurrentTrackTime = FormatHelper.FormatDurationCompact(0);
        CurrentTrackDuration = FormatHelper.FormatDurationCompact(0);
        CurrentTrackTimeNumber = 0;
        CurrentTrackDurationNumber = 0;

        // A total that was waiting for a playback that never got to sound is not this one's.
        _pendingDurationMs = null;
    }

    private void ClearPlayback()
    {
        // Stopping supersedes any pending async playback (e.g. a podcast resolve or radio
        // connect in flight). The engine stops before the station's connection closes, and
        // stopping it closes its source: the decoder ends, and a disc drive is given back,
        // which is what frees the CD for ripping (EnsureCdDriveFree).
        NewPlaybackEpoch();
        _engine?.Stop();
        CloseRadioStream();
        _loadedSource = null;
        _soundItem = null;
        _nextUp = null;
        _playbackContext?.Release();
        _playbackContext = null;
        OnPropertyChanged(nameof(PlaybackContextUpcoming));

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
            if (_engine is not { } engine)
            {
                return;
            }

            if (engine.IsActive)
            {
                engine.Resume();
                UiShowPlaying();
                return;
            }

            // Stopped with something still loaded: start it again. A station is tuned in
            // again (its connection closed with the stop); anything else starts from the top.
            if (CurrentStation is { } station && _currentPodcastStream == null)
            {
                PlayRadioStation(station);
                return;
            }

            if (_loadedSource is { } source)
            {
                var total = CurrentTrackDurationNumber;
                BeginPlayback(showLoading: source.ReadAheadMs > 0);
                _pendingDurationMs = total > 0 ? total : null;
                ApplyPendingDuration();
                StartEngine(source, _soundItem);
            }
        });
    }

    internal void Pause()
    {
        UI(PauseNow);
    }

    /// <summary>
    /// Pauses in this call, not in a later one. A track that starts paused (a skip while
    /// paused) is paused before the engine has read its first sound, so none of it is heard.
    /// UI thread only.
    /// </summary>
    private void PauseNow()
    {
        if (EngineActive)
        {
            _engine!.Pause();
            UiShowPaused();
        }
    }

    internal void Stop()
    {
        UI(() =>
        {
            if (EngineActive)
            {
                // The engine first, then the station's connection: see BeginPlayback. A
                // stopped station is tuned in again by Play, so nothing needs the old one.
                _engine!.Stop();
                CloseRadioStream();
                UiShowStopped();
            }
        });
    }

    // -- Shared playback handlers ---------------------------------------
    // The engine's events funnel here: end-of-track chaining, resume persistence,
    // Now Playing pivots, and per-track stop times.

    private long _lastMacNowPlayingPushMs = long.MinValue;

    /// <summary>
    /// A finished audiobook starts from the top next time - clear its resume point (the
    /// throttle only gets within ~5s of the end; this is the authoritative reset).
    /// </summary>
    private void FinishAudiobook()
    {
        if (CurrentPlayingItem is { Kind: MediaKind.Audiobook, Source: null } finishedBook)
        {
            finishedBook.LastPositionMs = 0;
            var finishedId = finishedBook.Id;
            FireAndForget(Task.Run(() => MediaCache.UpdatePlaybackPosition(finishedId, 0)), "audiobook finish reset");
        }
    }

    private void HandlePlaybackEnded()
    {
        FinishAudiobook();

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

        if (_playbackContext?.MoveNext() is { } next)
        {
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
        // A track change that started from a paused state stays paused. Every start goes
        // through here (StartEngine), so this covers every kind of source.
        if (_pauseWhenNextTrackStarts)
        {
            _pauseWhenNextTrackStarts = false;
            PauseNow();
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
                PauseNow();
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
}
