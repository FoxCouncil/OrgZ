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
using OrgZ.Services.DeviceHelper;
using System.Net.Http;
using Serilog;

namespace OrgZ.ViewModels;

/// <summary>Internet radio: play a station, its stream metadata, the stations of the user, and the country and genre filters.</summary>
internal partial class MainWindowViewModel : ObservableObject, IDisposable
{
    // Coalesces rapid radio-station clicks. Each click cancels the previous
    // pending switch and schedules a fresh one; only the final click survives
    // the debounce window.
    private CancellationTokenSource? _radioSwitchCts;

    // Radio is single-connection: a StreamSession owns the upstream pull (ICY de-interleave
    // or HLS client), pumps clean audio through an AudioPipe into the decoder's standard
    // input, and raises titles off the same bytes. Nothing else opens a network connection
    // for radio.
    private StreamSession? _radioStream;

    // The artwork of the station's current track (its address, or the picture itself), so a
    // title change with the same picture does not load it again.
    private object? _radioTrackArt;

    /// <summary>
    /// Closes the current station's upstream connection now. The caller has stopped the
    /// engine first, so the end of the station's bytes is not taken for the end of a stream.
    /// </summary>
    private void CloseRadioStream()
    {
        var session = _radioStream;
        _radioStream = null;
        session?.Dispose();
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
        if (_engine == null || station == null || station.Kind != MediaKind.Radio || string.IsNullOrEmpty(station.StreamUrl))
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

        // BeginPlayback stops the outgoing station HERE, not at the swap. Connecting is real
        // network work (redirects, playlist walks, TLS) that can run for seconds, and the
        // previous station's audio used to keep playing across all of it - the user picked
        // a new station and kept hearing the old one until the new one finished loading.
        // The barber pole runs from here until the new station's audio starts.
        //
        // The connect is done by OUR StreamSession, so it runs async with the podcast
        // pattern: epoch-stamp the request, show loading immediately, re-check the epoch
        // when the session lands so a superseded connect can't hijack whatever plays by then.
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
    /// Shows what a station plays now: the title and the picture its session read off the
    /// stream, or the station's own name and picture for null (an ad or talk break, or a
    /// stream that stopped naming its tracks). UI thread only.
    /// </summary>
    private void ShowRadioNowPlaying(StreamNowPlaying? nowPlaying)
    {
        if (nowPlaying is null)
        {
            _radioTrackArt = null;
            RestoreStationBranding();
            Helpers.TaskObserver.FireAndForget(LoadRadioTrackArtAsync(null), "radio track art");
            return;
        }

        // Per-track artwork: an address (iHeart EXTINF), or the picture itself (Ogg). A track
        // with none after one that had it: the station favicon returns, which
        // LoadRadioTrackArtAsync does for null.
        var art = nowPlaying.Art ?? (object?)nowPlaying.ArtUrl;
        if (!Equals(art, _radioTrackArt))
        {
            _radioTrackArt = art;
            Helpers.TaskObserver.FireAndForget(LoadRadioTrackArtAsync(nowPlaying.ArtUrl, nowPlaying.Art), "radio track art");
        }

        if (string.IsNullOrWhiteSpace(nowPlaying.Title))
        {
            // Idempotent branding restore, harmless at tune-in.
            RestoreStationBranding();
            return;
        }

        // iHeart-style streams pad titles with tracking attributes - scrub before display.
        var cleaned = IcyMetadata.CleanStreamTitle(nowPlaying.Title);

        UpdateMainStatus($"Playing: {cleaned}");

        string? artist = null;
        string? title = cleaned;

        var dashIdx = cleaned.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0)
        {
            artist = cleaned[..dashIdx].Trim();
            title = cleaned[(dashIdx + 3)..].Trim();
        }

        CurrentTrackLine1 = title ?? cleaned;
        CurrentTrackLine2 = artist ?? string.Empty;

        // Carry the art that's currently showing (per-track cover or the station favicon) -
        // SetMetadata rebuilds the whole SMTC entry, so omitting it drops the thumbnail on
        // every song change.
        PushNowPlaying(new NowPlayingMetadata(title, artist, CurrentStation?.Title, ArtUri: CurrentStation?.FaviconUrl, ArtBytes: _currentRadioArtBytes ?? _stationArtBytes));
    }

    /// <summary>
    /// Starts the engine on a live session: the decoder reads the session's audio from its
    /// standard input in place of a network connection of its own. UI thread.
    /// </summary>
    private void StartRadioPlayback(StreamSession session)
    {
        // The outgoing station was stopped and closed when this one was picked
        // (BeginPlayback), a whole network connect ago.
        CloseRadioStream();
        _radioStream = session;
        _radioTrackArt = null;

        var pipe = session.StartPumping();
        SetupNormalization(null);   // radio stream: no ReplayGain tag, plays unmodified

        if (CurrentStation is { } station)
        {
            CurrentTrackDuration = "LIVE";
            CurrentTrackDurationNumber = 0;
            IsSeekEnabled = false;

            CurrentTrackLine1 = station.Title ?? "Unknown Station";
            CurrentTrackLine2 = FormatTags(station.Tags);
        }

        // The read-ahead is the stream's cushion against a network that stalls (Settings >
        // Playback > Streaming Buffer Size; Medium = 3 s, matching the CD path). The session
        // is the network client, with its own reconnect logic.
        StartEngine(FfmpegSource.ForLive(pipe, (int)StreamingBufferMs(3000)));

        // Now-playing parsed off the same connection the audio rides, guarded against
        // station switches - an update that lands after this session was replaced must not
        // stamp its successor.
        session.NowPlayingChanged += nowPlaying => UI(() =>
        {
            if (ReferenceEquals(_radioStream, session))
            {
                ShowRadioNowPlaying(nowPlaying);
            }
        });

        // A fast station can deliver its first now-playing between StartPumping and the
        // subscription above; the session keeps it in Facts, so show it now.
        if (session.Facts.LiveTitle is { } earlyTitle)
        {
            ShowRadioNowPlaying(new StreamNowPlaying(earlyTitle, session.Facts.LiveArtUrl, session.Facts.LiveArt));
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
        if (await ShowAsync<bool>(dialog) != true)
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
