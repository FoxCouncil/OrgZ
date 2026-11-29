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

/// <summary>Internet radio: play a station, its stream metadata, the stations of the user, and the country and genre filters.</summary>
internal partial class MainWindowViewModel : ObservableObject, IDisposable
{
    // Coalesces rapid radio-station clicks. Each click cancels the previous
    // pending switch and schedules a fresh one; only the final click survives
    // the debounce window. Pairs with _playbackSwitchLock for race-safety
    // against libvlc's worker thread mid-transition.
    private CancellationTokenSource? _radioSwitchCts;

    // Radio is single-connection: a StreamSession owns the upstream pull (ICY de-interleave
    // or HLS client), pumps clean audio to VLC through PipeMediaInput, and raises titles off
    // the same bytes - which are injected into the playing Media via SetMeta, firing the
    // same MetaChanged event the radio handler already consumes. VLC never opens a network
    // connection for radio. The handle pairs the session with its MediaInput so teardown
    // can order them around the Media's own deferred dispose.
    private sealed record RadioStreamHandle(StreamSession Session, PipeMediaInput Input) : IDisposable
    {
        public void Dispose()
        {
            Session.Dispose();
            Input.Dispose();
        }
    }

    private RadioStreamHandle? _radioStream;

    /// <summary>Detaches the current radio stream and closes its upstream connection NOW; the returned handle's MediaInput still needs disposal after its Media (via DeferDispose).</summary>
    private RadioStreamHandle? TakeRadioStream()
    {
        var handle = _radioStream;
        _radioStream = null;
        handle?.Session.Dispose();
        return handle;
    }

    // -- Radio Filters --
    //
    // Both collections are seeded with "All" up front. RebuildRadioFilterOptions
    // clears and re-adds it alongside the live entries; pre-seeding matters
    // only at startup, before there's any radio data to rebuild from - without
    // it the ComboBox.SelectedItem binding ("All") has nothing to resolve
    // against and the dropdown renders blank.

    internal ObservableCollection<string> Countries { get; } = ["All"];

    internal ObservableCollection<string> Genres { get; } = ["All"];

    [ObservableProperty]
    private string _selectedCountry = Settings.Get("OrgZ.Radio.Country", "All");

    [ObservableProperty]
    private string _selectedGenre = Settings.Get("OrgZ.Radio.Genre", "All");

    // Set true during RebuildRadioFilterOptions's bounce-assignment so the
    // intermediate empty value doesn't trip ApplyFilter / Settings.Save.
    private bool _suppressFilterSideEffects;

    partial void OnSelectedCountryChanged(string value)
    {
        if (_suppressFilterSideEffects) return;
        ApplyFilter();
        Settings.Set("OrgZ.Radio.Country", value);
        Settings.Save();
    }

    partial void OnSelectedGenreChanged(string value)
    {
        if (_suppressFilterSideEffects) return;
        ApplyFilter();
        Settings.Set("OrgZ.Radio.Genre", value);
        Settings.Save();
    }

    internal void PlayRadioStation(MediaItem? station)
    {
        EnsurePlaybackReady();
        if (_player == null || station == null || station.Kind != MediaKind.Radio || string.IsNullOrEmpty(station.StreamUrl))
        {
            return;
        }
        _currentPodcastStream = null;

        // Debounce rapid clicks: cancel any pending switch, schedule a fresh one.
        // 120 ms is short enough to feel responsive on deliberate clicks, long
        // enough to coalesce double-clicks and mouse-wheel scrubs through the list.
        var freshCts = new CancellationTokenSource();
        var previousCts = Interlocked.Exchange(ref _radioSwitchCts, freshCts);
        previousCts?.Cancel();
        previousCts?.Dispose();
        var token = freshCts.Token;

        _ = Task.Delay(TimeSpan.FromMilliseconds(120), token).ContinueWith(t =>
        {
            if (t.IsCanceled || token.IsCancellationRequested)
            {
                return;
            }

            UI(() =>
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                _playbackOriginViewKey = SelectedSidebarItem?.ViewConfigKey;

                var shownStations = DisplayedItems;
                if (_playbackContext != null
                    && _playbackContext.MatchesSource(shownStations)
                    && _playbackContext.JumpTo(station))
                {
                    OnPropertyChanged(nameof(PlaybackContextUpcoming));
                    ExecutePlayRadio(station);
                    return;
                }

                _playbackContext?.Release();
                _playbackContext = new PlaybackContext(shownStations, station, ShuffleMode == ShuffleMode.On, ShuffleByPreference) { RepeatMode = RepeatMode };
                // See PlayMusicItem: the origin is the view the user picked in.
                OnPropertyChanged(nameof(PlaybackContextUpcoming));
                ExecutePlayRadio(station);
            });
        }, TaskScheduler.Default);
    }

    private void ExecutePlayRadio(MediaItem station)
    {
        SelectedItem = station;

        // Don't dispose - Avalonia's ref-counted bitmap lifecycle handles cleanup.
        // Explicit Dispose() while a render pass is in flight causes ObjectDisposedException.
        CurrentAlbumArt = null;
        _stationArtBitmap = null;
        _stationArtBytes = null;
        _currentRadioArtBytes = null;
        _radioTrackArtActive = false;

        PushNowPlaying(new NowPlayingMetadata(station.Title, station.Tags, "Internet Radio", ArtUri: station.FaviconUrl));

        if (!string.IsNullOrWhiteSpace(station.FaviconUrl))
        {
            Helpers.TaskObserver.FireAndForget(LoadFaviconAsync(station.FaviconUrl), "station favicon");
        }

        // Stop the outgoing station HERE, not at the swap. Connecting is real network work
        // (redirects, playlist walks, TLS) that can run for seconds, and the previous
        // station's audio used to keep playing across all of it - the user picked a new
        // station and kept hearing the old one until the new one finished loading.
        // Suppressing the Stopped event keeps the barber pole running continuously instead
        // of blinking off, the same way the podcast resolve does it below.
        if (_player is { } outgoing && outgoing.State is VLCState.Opening or VLCState.Buffering or VLCState.Playing or VLCState.Paused)
        {
            _suppressStoppedLoadingClear = true;
            outgoing.Stop();
        }

        // Connecting is real network work (redirects, playlist walks, TLS) done by OUR
        // StreamSession now, not libvlc - so it runs async with the podcast pattern:
        // epoch-stamp the request, show loading immediately, re-check the epoch when the
        // session lands so a superseded connect can't hijack whatever plays by then.
        var epoch = NewPlaybackEpoch();
        BeginPlayback();
        FireAndForget(ConnectRadioAsync(station, epoch), "radio connect");

        ApplyPerTrackOptions(station);

        station.LastPlayed = DateTime.UtcNow;
        station.PlayCount++;
        if (station.Source == "user")
        {
            MediaCache.SetLastPlayed(station.Id, station.LastPlayed.Value);
            MediaCache.IncrementPlayCount(station.Id);
        }
        else
        {
            // Bundled stations have no Media row - the UPDATEs above would hit zero rows
            // and this play would vanish at restart. Their state lives in RadioState.
            RadioStore.BumpRadioPlay(station.Id, station.LastPlayed.Value);
        }
        RememberLastTrack(station);

        UpdateNavigationButtons();
    }

    /// <summary>Connects the single upstream pull for a station, then hands the live session to the swap. Resumes on the UI thread (launched from it).</summary>
    private async Task ConnectRadioAsync(MediaItem station, int epoch)
    {
        StreamSession session;
        try
        {
            session = await StreamSession.ConnectAsync(station.StreamUrl!, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // A throwing connect (DNS, TLS, socket teardown) used to fault an unobserved
            // task: the barber pole spun forever and nothing was logged.
            _log.Error(ex, "Radio connect threw for {Url}", station.StreamUrl);
            if (epoch == _playbackEpoch)
            {
                IsPlaybackLoading = false;
                UpdateMainStatus("Couldn't connect to this station.");
            }
            return;
        }

        // Same guard as the podcast resolve: if the user moved on mid-connect, this session
        // must not start playing over whatever superseded it.
        if (epoch != _playbackEpoch)
        {
            _log.Debug("Radio connect superseded (epoch {Epoch} != current {Current}); dropping session for {Url}", epoch, _playbackEpoch, station.StreamUrl);
            session.Dispose();
            return;
        }

        if (!session.IsLive)
        {
            _log.Warning("Radio connect failed for {Url}: {Detail}", station.StreamUrl, session.Facts.Detail);
            session.Dispose();
            IsPlaybackLoading = false;
            UpdateMainStatus($"Station unreachable: {session.Facts.Detail}");
            return;
        }

        StartRadioPlayback(session);
    }

    /// <summary>
    /// The handler for a radio Media's meta changes.
    ///
    /// libVLC raises the event on the thread that changed the value: the UI thread for a
    /// title the session injects with SetMeta, libVLC's input thread for a picture embedded
    /// in the stream (ogg, flac). On libVLC's thread the event lock of that Media is held,
    /// and three things wait for that thread or that lock: Stop, Play(next) (it joins the
    /// input thread of the Media it replaces) and an event detach. A handler that waits
    /// there for a lock the switching thread holds never gets it, and the window hangs.
    ///
    /// So on libVLC's thread the handler does nothing that can wait: no lock, no read of
    /// the native handle. It notes which value changed and returns, and the UI thread
    /// reads the value. An event raised on the UI thread itself (SetMeta) reads the value
    /// at once, as it was set. Either way the value is shown from a posted UI job, and a
    /// late event for a Media that was replaced finds it is not the current one and
    /// leaves it alone.
    /// </summary>
    private EventHandler<MediaMetaChangedEventArgs> RadioMetaHandler(Media thisMedia) => (_, e) =>
    {
        var changed = e.MetadataType;
        if (changed is not (MetadataType.ArtworkURL or MetadataType.NowPlaying))
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            if (TryReadRadioMeta(thisMedia, changed, out var value))
            {
                UI(() => ShowRadioMeta(thisMedia, changed, value));
            }
        }
        else
        {
            UI(() =>
            {
                if (TryReadRadioMeta(thisMedia, changed, out var value))
                {
                    ShowRadioMeta(thisMedia, changed, value);
                }
            });
        }
    };

    /// <summary>
    /// Reads a meta value of a radio Media. UI thread only. False when the Media is not
    /// the current one: it may be freed already, so its native handle is not read.
    /// </summary>
    private bool TryReadRadioMeta(Media thisMedia, MetadataType changed, out string? value)
    {
        // ClearPlayback and Dispose retire the current Media under this lock before they
        // free it, so a Media that is still the current one here is not freed during the read.
        lock (_playbackSwitchLock)
        {
            if (!ReferenceEquals(_currentMedia, thisMedia))
            {
                value = null;
                return false;
            }

            value = thisMedia.Meta(changed);
            return true;
        }
    }

    /// <summary>Shows a radio Media's changed value. UI thread only.</summary>
    private void ShowRadioMeta(Media thisMedia, MetadataType changed, string? value)
    {
        // Re-check: a station switch could have landed between the read and this job.
        if (!ReferenceEquals(_currentMedia, thisMedia))
        {
            return;
        }

        // Per-track artwork: injected by the session (iHeart EXTINF) or set by VLC itself
        // when the stream embeds pictures (ogg/flac -> file:// art-cache URL). Empty/absent
        // means this track has none - fall back to the station favicon.
        if (changed == MetadataType.ArtworkURL)
        {
            Helpers.TaskObserver.FireAndForget(LoadRadioTrackArtAsync(value), "radio track art");
            return;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            // VLC clearing its own meta (startup, stream transitions) - breaks no longer
            // ride this channel (SetMeta rejects empties). Idempotent branding restore,
            // harmless at tune-in.
            RestoreStationBranding();
            return;
        }

        // iHeart-style streams pad titles with tracking attributes - scrub before display.
        var nowPlaying = IcyMetadata.CleanStreamTitle(value);

        UpdateMainStatus($"Playing: {nowPlaying}");

        string? artist = null;
        string? title = nowPlaying;

        var dashIdx = nowPlaying.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0)
        {
            artist = nowPlaying[..dashIdx].Trim();
            title = nowPlaying[(dashIdx + 3)..].Trim();
        }

        CurrentTrackLine1 = title ?? nowPlaying;
        CurrentTrackLine2 = artist ?? string.Empty;

        // Carry the art that's currently showing (per-track cover or the station favicon) -
        // SetMetadata rebuilds the whole SMTC entry, so omitting it drops the thumbnail on
        // every song change.
        PushNowPlaying(new NowPlayingMetadata(title, artist, CurrentStation?.Title, ArtUri: CurrentStation?.FaviconUrl, ArtBytes: _currentRadioArtBytes ?? _stationArtBytes));
    }

    /// <summary>
    /// Test seam: makes <paramref name="media"/> the current radio Media with the handler a
    /// real station gets, without a player or a network session.
    /// </summary>
    internal void AdoptRadioMediaForTests(Media media)
    {
        lock (_playbackSwitchLock)
        {
            _currentMedia = media;
            _currentMediaMetaHandler = RadioMetaHandler(media);
            media.MetaChanged += _currentMediaMetaHandler;
        }
    }

    /// <summary>
    /// Atomic swap onto a live session: VLC reads the session's audio through a
    /// PipeMediaInput instead of opening its own connection. The lock keeps any concurrent
    /// path out of the swap, exactly like the URL-based path this replaces.
    /// </summary>
    private void StartRadioPlayback(StreamSession session)
    {
        lock (_playbackSwitchLock)
        {
            var previousMedia = _currentMedia;
            var previousHandler = _currentMediaMetaHandler;
            var previousRadio = _radioStream;
            previousRadio?.Session.Dispose();   // old station's upstream closes NOW, not when GC gets around to it

            var pipe = session.StartPumping();
            var input = new PipeMediaInput(pipe);
            _radioStream = new RadioStreamHandle(session, input);

            _currentMedia = new Media(_vlc, input);
            SetupNormalization(null);   // radio stream: no ReplayGain tag, plays unmodified

            // Callback media reads through libvlc's imem-style access, so file-caching is
            // the buffering knob (network-caching only governs VLC's own network access,
            // which radio no longer uses - the session is the network client, with its own
            // reconnect logic replacing :http-reconnect). Medium = 3s, matching the CD path.
            _currentMedia.AddOption($":file-caching={StreamingBufferMs(3000)}");

            var thisMedia = _currentMedia;
            var handler = RadioMetaHandler(thisMedia);
            thisMedia.MetaChanged += handler;
            _currentMediaMetaHandler = handler;

            // No Stop() immediately before this Play(). libvlcsharp's Stop+Play back to back
            // is two native transitions in a row and is more crash-prone than the single
            // transition Play(newMedia) performs internally. ExecutePlayRadio does stop the
            // outgoing station, but at the click - a whole network connect earlier - so the
            // two transitions are never adjacent. The 120 ms debounce in PlayRadioStation +
            // the lock here + the deferred dispose is the safe combination.
            if (!_player.Play(thisMedia))
            {
                _log.Error("libvlc Play returned false for radio session");
            }

            // Now-playing parsed off the same connection the audio rides, injected on the
            // UI thread under the swap lock, guarded against station switches - an update
            // that lands after this Media is gone must not stamp its successor (or touch a
            // disposed native handle). Real titles and covers ride SetMeta so the handler
            // above stays the consumer for demuxed AND injected values alike (ArtworkURL is
            // the same slot VLC fills when a stream embeds pictures). CLEAR states are the
            // exception: LibVLCSharp's SetMeta throws ArgumentNullException on null AND
            // empty strings (it killed the curator once), so ad breaks and art-less tracks
            // bypass the meta channel and restore station branding / favicon directly.
            string? lastInjectedArt = null;
            session.NowPlayingChanged += nowPlaying => UI(() =>
            {
                var revertArt = false;
                lock (_playbackSwitchLock)
                {
                    if (!ReferenceEquals(_currentMedia, thisMedia))
                    {
                        return;
                    }
                    if (nowPlaying != null)
                    {
                        if (nowPlaying.ArtUrl != lastInjectedArt)
                        {
                            lastInjectedArt = nowPlaying.ArtUrl;
                            if (nowPlaying.ArtUrl != null)
                            {
                                thisMedia.SetMeta(MetadataType.ArtworkURL, nowPlaying.ArtUrl);
                            }
                            else
                            {
                                revertArt = true;   // track with art → track without: favicon returns
                            }
                        }
                        thisMedia.SetMeta(MetadataType.NowPlaying, nowPlaying.Title);
                    }
                }

                // Outside the lock - these touch UI state and kick off fetches.
                if (nowPlaying == null)
                {
                    lastInjectedArt = null;
                    RestoreStationBranding();
                    Helpers.TaskObserver.FireAndForget(LoadRadioTrackArtAsync(null), "radio track art");
                }
                else if (revertArt)
                {
                    Helpers.TaskObserver.FireAndForget(LoadRadioTrackArtAsync(null), "radio track art");
                }
            });

            // A fast station can deliver its first now-playing between StartPumping and the
            // subscription above; the session keeps it in Facts, so stamp it now.
            if (session.Facts.LiveTitle is { } earlyTitle)
            {
                if (session.Facts.LiveArtUrl is { } earlyArt)
                {
                    lastInjectedArt = earlyArt;
                    thisMedia.SetMeta(MetadataType.ArtworkURL, earlyArt);
                }
                thisMedia.SetMeta(MetadataType.NowPlaying, earlyTitle);
            }

            DeferDispose(previousMedia, previousHandler, previousRadio);
        }
    }

    /// <summary>A station the user typed in: three separate fields, never one packed string.</summary>
    public sealed record NewUserStation(string? Name, string Url, string? Genre);

    /// <summary>
    /// Removes a user-added station, with confirmation. Bundled stations aren't removable -
    /// they're the shipped catalogue - so those get a status line instead of a dialog.
    /// </summary>
    internal async Task RemoveUserStationAsync(MediaItem? station)
    {
        if (station is null || station.Kind != MediaKind.Radio)
        {
            return;
        }

        if (station.Source != "user")
        {
            UpdateMainStatus("Only stations you added can be removed — bundled ones are the shipped catalogue.");
            return;
        }

        var dialog = new ConfirmDialog("Remove Station", $"Remove “{station.Title}” from your stations?", "Remove");
        if (await dialog.ShowDialog<bool>(_window) != true)
        {
            return;
        }

        RadioStore.RemoveUserStation(station.Id);
        _allItems.Remove(station);
        InvalidateView("Radio");
        InvalidateView("Favorites");
        ApplyFilter();
        UpdateMainStatus($"Removed “{station.Title}”.");
    }

    [RelayCommand]
    internal void AddUserStation(NewUserStation? input)
    {
        // Was a pipe-delimited "name|url|genre" string, which quietly corrupted any station
        // whose NAME contained a '|' - the split handed the rest of the name to the URL
        // field and the station silently failed to add.
        if (input is null || string.IsNullOrWhiteSpace(input.Url))
        {
            UpdateMainStatus("Station not added — a stream URL is required.");
            return;
        }

        var url = input.Url.Trim();
        var name = string.IsNullOrWhiteSpace(input.Name) ? url : input.Name.Trim();
        var genre = input.Genre?.Trim() ?? string.Empty;

        if (!Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            UpdateMainStatus($"Station not added — “{url}” isn't a valid URL.");
            return;
        }

        // The genre is whatever the user picked in the dialog - no fuzzy
        // normalization in the app; curation-time mapping lives in the tool.
        var genreEnum = RadioGenres.FromDisplayName(genre);

        var station = new MediaItem
        {
            Id = $"user:{Guid.NewGuid()}",
            Kind = MediaKind.Radio,
            Source = "user",
            Title = name,
            StreamUrl = url,
            Tags = genreEnum == RadioGenre.Unknown ? null : genreEnum.DisplayName(),
        };

        RadioStore.UpsertRadioStations([station]);
        _allItems.Add(station);

        // Rebuild (not just re-filter) so a genre new to the dataset shows up
        // in the Genre dropdown immediately.
        RebuildRadioFilterOptions();
    }

    private void RebuildRadioFilterOptions()
    {
        // Capture intent from Settings, not from SelectedCountry/Genre. The
        // ComboBox binds at startup while Countries/Genres still only contain
        // "All"; Avalonia's ComboBox can't resolve the persisted "Canada"
        // against an empty items list and silently leaves SelectedItem null.
        // Settings is the durable source of truth here.
        var prevCountry = Settings.Get("OrgZ.Radio.Country", "All");
        var prevGenre   = Settings.Get("OrgZ.Radio.Genre",   "All");

        var radioItems = _allItems.Where(i => i.Kind == MediaKind.Radio);

        Countries.Clear();
        Countries.Add("All");
        foreach (var country in radioItems
            .Where(s => !string.IsNullOrWhiteSpace(s.Country))
            .Select(s => s.Country!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order())
        {
            Countries.Add(country);
        }

        Genres.Clear();
        Genres.Add("All");
        // Genre dropdown lists the RadioGenre display names that actually
        // appear in the current dataset, in canonical taxonomy order.
        var activeGenres = radioItems
            .Where(s => !string.IsNullOrWhiteSpace(s.Tags))
            .Select(s => s.Tags!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var genre in RadioGenres.All)
        {
            var name = genre.DisplayName();
            if (activeGenres.Contains(name))
            {
                Genres.Add(name);
            }
        }

        var resolvedCountry = Countries.Contains(prevCountry) ? prevCountry : "All";
        var resolvedGenre   = Genres.Contains(prevGenre)     ? prevGenre   : "All";

        // Bounce through "" before assigning the resolved value. The Avalonia
        // ComboBox bound while Countries/Genres still only contained "All";
        // it silently rendered blank because SelectedItem couldn't resolve
        // against the small items list. Just calling OnPropertyChanged isn't
        // enough - the binding reports the same value and Avalonia's ComboBox
        // doesn't re-pick its SelectedItem. Forcing a real value change makes
        // the ComboBox re-evaluate SelectedItem against the now-populated
        // items collection. ApplyFilter / Settings.Save are suppressed during
        // the bounce; we call ApplyFilter once at the end with the real value.
        _suppressFilterSideEffects = true;
        try
        {
            SelectedCountry = string.Empty;
            SelectedCountry = resolvedCountry;
            SelectedGenre   = string.Empty;
            SelectedGenre   = resolvedGenre;
        }
        finally
        {
            _suppressFilterSideEffects = false;
        }

        ApplyFilter();
    }

    private static string FormatTags(string? tags)
    {
        if (string.IsNullOrWhiteSpace(tags))
        {
            return string.Empty;
        }

        return string.Join(" \u00B7 ", tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
