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

internal partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private static readonly ILogger _log = Logging.For<MainWindowViewModel>();

    // Cancelled by Dispose: the lifetime token for background loops (job reattach polling,
    // and anything else that must not outlive the window that started it).
    private readonly CancellationTokenSource _vmCts = new();

    private const string ICON_PLAY = "fa-solid fa-play";

    private readonly Thickness ICON_PLAY_PADDING = new(4, 0, 0, 0);

    private const string ICON_PAUSE = "fa-solid fa-pause";

    private readonly Thickness ICON_PAUSE_PADDING = new(0, 0, 0, 0);

    private readonly MainWindow _window;

    // The background service as this window sees it. A headless window has none, so a
    // picture for the manual or a window test never shows the service of the computer it runs on.
    private readonly Services.DeviceHelper.DeviceHelperClient _serviceClient;

#if WINDOWS
    private TaskbarThumbBarService? _thumbBarService;
#endif

    // The one OS now-playing surface for this platform (MPRIS / macOS / SMTC), chosen at init.
    private INowPlayingIntegration? _nowPlaying;

    private MusicFolderWatcher? _folderWatcher;

    private bool isSeeking = false;

    private List<MediaItem> _allItems = [];

    private ListViewConfig? _activeViewConfig;

    private MediaItem? CurrentPlayingItem => _playbackContext?.CurrentItem;

    /// <summary>
    /// The playing item when it's a local FILE (any kind PlayMusicItem handles - music, audiobook,
    /// a local podcast file); null for radio/CD/podcast streams. Gating this on Music alone left a
    /// playing audiobook showing "Unknown Title / Unknown Artist" on the LCD while the grid knew
    /// better, and kept the play button from restarting one.
    /// </summary>
    private MediaItem? CurrentFileItem => CurrentPlayingItem?.Kind is MediaKind.Music or MediaKind.Audiobook or MediaKind.Podcast ? CurrentPlayingItem : null;

    private MediaItem? CurrentStation => CurrentPlayingItem?.Kind == MediaKind.Radio ? CurrentPlayingItem : null;

    [ObservableProperty]
    private StatusBarViewModel _statusBar = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCdViewActive), nameof(SearchPlaceholder), nameof(ShowNoSearchResults), nameof(ShowBurnButton), nameof(CanSyncToIPod), nameof(CanSyncPodcasts), nameof(CanSyncToDevice), nameof(ShowEmptyView), nameof(EmptyViewMessage))]
    private SidebarItem? _selectedSidebarItem;

    /// <summary>
    /// Watermark text for the search box. Mirrors whatever the active
    /// sidebar entry calls itself - "Search Music...", "Search Radio...",
    /// "Search Best of 2024..." for a playlist named "Best of 2024", etc.
    /// Falls back to "Search..." when no sidebar item is selected.
    /// </summary>
    public string SearchPlaceholder =>
        SelectedSidebarItem?.Name is { Length: > 0 } name
            ? $"Search {name}…"
            : "Search…";

    internal ObservableCollection<SidebarItem> LibraryItems { get; } = [];

    internal ObservableCollection<SidebarItem> DeviceItems { get; } = [];

    private Avalonia.Threading.DispatcherTimer? _podcastCheckTimer;

    // Handlers on process-wide singletons, kept so Dispose can detach them (see the ctor).
    private Action? _onSubscriptionsRefreshed;
    private Action<string>? _onMessageLogged;
    private Action<Models.PodcastFeed, Models.PodcastEpisode>? _onDownloadStarted;
    private Action<Services.Podcast.DownloadProgress>? _onDownloadProgress;
    private Action<Models.PodcastFeed, Models.PodcastEpisode>? _onDownloadCompleted;
    private Action<long, Exception>? _onDownloadFailed;

    /// <summary>
    public PodcastsViewModel Podcasts { get; private set; } = null!;

    public AudiobooksViewModel Audiobooks { get; private set; } = null!;

    /// <summary>The audiobook library items (downloaded books' chapter files) the owned-books shelf is built from.</summary>
    internal IEnumerable<MediaItem> AudiobookItems => _allItems.Where(i => i.Kind == MediaKind.Audiobook);

    /// <summary>
    /// Rebuilds the LibraryItems list. Called on startup and when sidebar-affecting settings change.
    /// </summary>
    internal void RebuildLibraryItems()
    {
        var selectedKey = SelectedSidebarItem?.ViewConfigKey;
        LibraryItems.Clear();

        LibraryItems.Add(new() { Name = "Music",      Icon = "fa-solid fa-music",           Category = "LIBRARY", IsEnabled = true,  Kind = MediaKind.Music, ViewConfigKey = "Music" });
        LibraryItems.Add(new() { Name = "Radio",      Icon = "fa-solid fa-tower-broadcast", Category = "LIBRARY", IsEnabled = true,  Kind = MediaKind.Radio, ViewConfigKey = "Radio" });
        LibraryItems.Add(new() { Name = "Podcasts",   Icon = "fa-solid fa-podcast",         Category = "LIBRARY", IsEnabled = true,  Kind = MediaKind.Podcast, ViewConfigKey = "Podcasts" });
        // No Kind on purpose: the footer uses the generic item-count stats (the Music footer's
        // song totals don't fit books), keyed by the "Audiobooks" label mapping.
        LibraryItems.Add(new() { Name = "Audiobooks", Icon = "fa-solid fa-headphones",      Category = "LIBRARY", IsEnabled = true,  ViewConfigKey = "Audiobooks" });

        if (Settings.Get("OrgZ.BadFormat.ShowInSidebar", false))
        {
            LibraryItems.Add(new() { Name = "Bad Format", Icon = "fa-solid fa-triangle-exclamation", Category = "LIBRARY", IsEnabled = true, ViewConfigKey = "BadFormat" });
        }

        // Preserve selection if the current view still exists after the rebuild.
        if (selectedKey != null)
        {
            var restore = LibraryItems.FirstOrDefault(i => i.ViewConfigKey == selectedKey);
            if (restore != null)
            {
                SelectedSidebarItem = restore;
            }
        }
    }

    // -- Headless seeding seam --
    // Generic hooks the docs-screenshot runner uses to drive views. No
    // screenshot-specific data or orchestration lives in the app: UpdateData,
    // DeviceItems/LibraryItems/PlaylistItems, and the playback/LCD
    // properties are already internal/public, so the runner composes scenes from
    // those plus the four primitives below.

    /// <summary>Replaces the backing item list. Pair with <see cref="RefreshView"/>
    /// or a sidebar selection to re-run the filter. Bumps the cache version so a subsequent
    /// same-view switch rebuilds instead of serving the pre-replacement cached view.</summary>
    internal void SetItems(IReadOnlyList<MediaItem> items)
    {
        _allItems = items.ToList();
        _dataVersion++;
    }

    /// <summary>Re-applies the active view's filter.</summary>
    internal void RefreshView() => ApplyFilter();

    /// <summary>
    /// Connects a device the way device detection does: sidebar entry, view, library read.
    /// A headless window has no detection service running, so a test hands the device in here.
    /// </summary>
    internal Task ConnectDeviceForTests(ConnectedDevice device) => HandleDeviceConnectedAsync(device);

    /// <summary>The CD-track backing list, for seeding an inserted disc.</summary>
    internal IList<MediaItem> CdTrackList => _cdTracks;

    /// <summary>Sets the transport control to its playing (pause) glyph.</summary>
    internal void ShowPlayingState()
    {
        ButtonPlayPauseIcon = ICON_PAUSE;
        ButtonPlayPausePadding = ICON_PAUSE_PADDING;
    }

    public MainWindowViewModel(MainWindow window) : this(window, headless: false)
    {
    }

    // Headless/screenshot construction skips LibVLC + audio output + OS-shell
    // wiring (MPRIS, macOS Now Playing) so the docs-screenshot harness can render
    // the window with seeded data and no native dependencies. The player fields
    // stay null because no playback path runs in this mode.
    internal MainWindowViewModel(MainWindow window, bool headless)
    {
        _window = window;
        _serviceClient = headless ? Services.DeviceHelper.DeviceHelperClient.None : Services.DeviceHelper.DeviceHelperClient.Machine;

        if (!headless)
        {
            // OFF the constructor's critical path. `new LibVLC()` scans libvlc's plugin
            // directory to build its cache, and on a first run - cold disk, every DLL
            // getting virus-scanned as it's touched - that measured TWENTY SECONDS on a
            // clean install, against about five for everything else in startup combined.
            // Doing it here meant nothing was drawn until it finished, so a slow launch was
            // indistinguishable from a hang. The window paints first now; playback comes up
            // behind it, and anything that needs it waits via EnsurePlaybackReady().
            _playbackInit = Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                InitializePlayback();
                _log.Information("startup: playback engine ready after {Ms} ms (background)", sw.ElapsedMilliseconds);
            });
        }

        ButtonPlayPausePadding = ICON_PLAY_PADDING;

        Podcasts = new PodcastsViewModel(this);
        Audiobooks = new AudiobooksViewModel(this);
        // Load persisted subscriptions up front so the store's left-column "Subscribed" section and
        // the subscriptions view are populated on startup. Subscriptions no longer live in the
        // sidebar, so a count change doesn't rebuild the library list - the panel binds the set
        // directly and updates reactively.
        Podcasts.ReloadSubscriptions();

        // Apply the global podcast rules on a cadence: on startup, when a check is due,
        // refresh every subscription (auto-download new episodes + prune per the Keep
        // policy). Reload the panel's subscription tiles once a pass finishes.
        // These are PROCESS-WIDE singletons, so the handlers are kept in fields and detached
        // in Dispose. Subscribing with throwaway lambdas leaked a whole ViewModel per
        // subscription - which the docs-screenshot runner (several VMs per process) turned
        // from theory into a real pile of live objects driving a dead window.
        _onSubscriptionsRefreshed = () => UI(() => Podcasts.ReloadSubscriptions());
        Services.Podcast.PodcastSubscriptionService.Instance.RefreshCompleted += _onSubscriptionsRefreshed;

        // Warnings and errors of this run, for the badge in the status bar and the window behind it.
        // The lines come in on the thread that logged them.
        _onMessageLogged = line => UI(() => AddMessage(line));
        foreach (var line in Services.MessageLogSink.Instance.Attach(_onMessageLogged))
        {
            Messages.Add(line);
        }

        StatusBar.ErrorCount = Messages.Count;
        if (Services.Podcast.PodcastSettings.IsDueForCheck)
        {
            FireAndForget(Services.Podcast.PodcastSubscriptionService.Instance.RefreshNowAsync(App.FolderPath), "podcast subscription refresh");
        }
        else if (Services.Podcast.PodcastSettings.IsRetentionDue)
        {
            // Manual check mode still prunes: the Keep policy is housekeeping, not a fetch.
            FireAndForget(Services.Podcast.PodcastSubscriptionService.Instance.ApplyRetentionNowAsync(App.FolderPath), "podcast retention pass");
        }

        // Surface podcast download progress on the LCD busy display (same as ripping/import).
        // The service's events fire from background threads, so marshal each to the UI thread.
        var podcastDownloads = Services.Podcast.PodcastDownloadService.Instance;
        _onDownloadStarted = (_, ep) => UI(() => OnPodcastDownloadStarted(ep));
        _onDownloadProgress = p => UI(() => OnPodcastDownloadProgress(p));
        _onDownloadCompleted = (_, ep) => UI(() => OnPodcastDownloadFinished(ep.Id));
        _onDownloadFailed = (epId, _) => UI(() => OnPodcastDownloadFinished(epId));
        podcastDownloads.Started += _onDownloadStarted;
        podcastDownloads.ProgressChanged += _onDownloadProgress;
        podcastDownloads.Completed += _onDownloadCompleted;
        podcastDownloads.Failed += _onDownloadFailed;

        // Initialize shuffle/repeat visual state from saved settings
        ShuffleOpacity = ShuffleMode == ShuffleMode.On ? 1.0 : 0.4;
        RepeatIcon = RepeatMode == RepeatMode.One ? "fa-solid fa-arrow-rotate-left" : "fa-solid fa-repeat";
        RepeatOpacity = RepeatMode == RepeatMode.Off ? 0.4 : 1.0;

        RebuildLibraryItems();

        var savedView = Settings.Get("OrgZ.ActiveView", "Music");
        SelectedSidebarItem = FlattenedPlaylistItems().FirstOrDefault(i => i.ViewConfigKey == savedView && !i.IsPlaylistFolder) ?? LibraryItems.FirstOrDefault(i => i.ViewConfigKey == savedView) ?? LibraryItems[0];
    }

    internal void UpdateData()
    {
        // The enumeration lives inside the UI post (same shape as UpdateTitle): _allItems is
        // UI-thread-only, and this method gets called from Task.Run bodies (analysis loop,
        // rip completion). Enumerating on the calling thread here was a live
        // "collection was modified" crash whenever the library changed mid-analysis.
        UI(() =>
        {
            // Whole-library totals are only the truth when nothing is filtering the Music
            // view. With a search active the footer belongs to UpdateViewStats (which sums
            // the filtered set) - both used to write these three, so whichever dispatcher
            // post landed last won and a searched footer got silently stomped with
            // library-wide numbers.
            if (StatusBar.ActiveKind == MediaKind.Music && !string.IsNullOrWhiteSpace(SearchText))
            {
                return;
            }

            StatusBar.TotalSongs = MusicItems.Count();
            StatusBar.TotalDuration = TimeSpan.FromTicks(MusicItems.Sum(x => x.Duration?.Ticks ?? 0));
            StatusBar.TotalFileSize = MusicItems.Sum(x => x.FileSize ?? 0L);
        });
    }

    internal void UpdateTitle()
    {
        UI(() =>
        {
            string sep = " - ";

            List<string> parts = [];

            parts.Add($"OrgZ v{App.Version}");
            parts.Add(App.FolderPath);

            var musicCount = MusicItems.Count();
            if (musicCount > 0)
            {
                parts.Add($"({musicCount} files)");
            }

            _window.Title = string.Join(sep, parts);
        });
    }

    internal void UpdateNavigationButtons()
    {
        if (_playbackContext == null)
        {
            IsBackTrackButtonEnabled = false;
            IsNextTrackButtonEnabled = false;
#if WINDOWS
            _thumbBarService?.SetNavigationEnabled(false, false);
#endif
            _nowPlaying?.SetNavigationEnabled(false, false);
            return;
        }

        IsBackTrackButtonEnabled = _playbackContext.HasPrevious;
        IsNextTrackButtonEnabled = _playbackContext.HasNext;
#if WINDOWS
        _thumbBarService?.SetNavigationEnabled(IsBackTrackButtonEnabled, IsNextTrackButtonEnabled);
#endif
        _nowPlaying?.SetNavigationEnabled(IsBackTrackButtonEnabled, IsNextTrackButtonEnabled);
    }

    internal void UpdateMainStatus(string status)
    {
        UI(() =>
        {
            StatusBar.MainStatus = status;
        });
    }

    private void UpdateGenericStatusBar()
    {
        var count = FilteredItems.Count;
        var viewKey = SelectedSidebarItem?.ViewConfigKey ?? "";

        var label = viewKey switch
        {
            "Favorites" => "songs",
            "BadFormat" => "issues",
            "CdAudio" => "tracks",
            "Audiobooks" => "audiobooks",
            _ when viewKey.StartsWith("Playlist:") => "tracks",
            _ when viewKey.StartsWith("Device:") => "tracks",
            _ => "items"
        };

        var duration = TimeSpan.FromTicks(FilteredItems.Where(i => i.Duration.HasValue).Sum(i => i.Duration!.Value.Ticks));
        var fileSize = FilteredItems.Sum(i => i.FileSize ?? 0L);

        UI(() =>
        {
            StatusBar.ItemCount = count;
            StatusBar.ItemLabel = label;
            StatusBar.ItemDuration = duration;
            StatusBar.ItemFileSize = fileSize;
        });
    }

    private static void UI(Action action)
    {
        Dispatcher.UIThread.Post(action);
    }

    /// <summary>
    /// Async overload: an <c>async</c> lambda handed to the Action overload becomes
    /// async-void - its exceptions bypass every handler and take the process down (or
    /// vanish, depending on the runtime's mood). This overload awaits the task and turns
    /// a fault into a log line instead.
    /// </summary>
    private static void UI(Func<Task> action)
    {
        Dispatcher.UIThread.Post(() => TaskObserver.Run(action, "Async UI task"));
    }

    /// <summary>Shim over <see cref="TaskObserver.FireAndForget"/> - kept so the VM's many call sites stay short.</summary>
    private static void FireAndForget(Task task, string what) => TaskObserver.FireAndForget(task, what);

    public void Dispose()
    {
        _vmCts.Cancel();   // stop background loops (job reattach polling) before teardown

        // Detach from the process-wide singletons first: they outlive this ViewModel, and a
        // handler left attached keeps the whole VM (and its window) alive and reachable.
        if (_onMessageLogged is not null)
        {
            Services.MessageLogSink.Instance.Detach(_onMessageLogged);
        }

        if (_onSubscriptionsRefreshed is not null)
        {
            Services.Podcast.PodcastSubscriptionService.Instance.RefreshCompleted -= _onSubscriptionsRefreshed;
        }
        var downloads = Services.Podcast.PodcastDownloadService.Instance;
        if (_onDownloadStarted is not null) { downloads.Started -= _onDownloadStarted; }
        if (_onDownloadProgress is not null) { downloads.ProgressChanged -= _onDownloadProgress; }
        if (_onDownloadCompleted is not null) { downloads.Completed -= _onDownloadCompleted; }
        if (_onDownloadFailed is not null) { downloads.Failed -= _onDownloadFailed; }

        // The share browse ticks every 30s against MediaCache and the sidebar; left running
        // it kept scanning through a disposed VM.
        _shareScanTimer?.Stop();
        _shareScanTimer = null;
        _podcastCheckTimer?.Stop();
        _podcastCheckTimer = null;

        // Keep Running After OrgZ Closes > Library sharing: unchecked means the share dies
        // with the app (LoadAsync re-asserts it next launch while the setting stays on).
        // Bounded wait - shutdown must not hang on a dead service socket.
        if (Settings.Get("OrgZ.Services.Sharing.Enabled", false) && !Settings.Get("OrgZ.Services.KeepAlive.Sharing", false))
        {
            try
            {
                _serviceClient.StopShareAsync().Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                _log.Debug(ex, "Stopping the share on exit failed");
            }
        }

        // In-flight jobs stop with the window that started them.
        _ripCts?.Cancel();
        _burnCts?.Cancel();
        _deviceSyncScopes.CancelAll();

        // The bit-perfect engine owns a decoder process and a pump thread.
        _flacEngine?.Dispose();

        _folderWatcher?.Dispose();
        _deviceDetection?.Dispose();
        foreach (var scanCts in _deviceScanCts.Values)
        {
            scanCts.Cancel();   // disposal happens in the scan's own finally
        }
#if WINDOWS
        _thumbBarService?.Dispose();
#endif
        _nowPlaying?.Dispose();
        _audioOutput.SavePersistedSelections();
        _audioTap?.Dispose();
        _audioOutput.Dispose();

        // Say goodbye on the way out, in this order.
        //
        // The sessions go first (above), then the services they advertised, then the responder
        // that carries the announcements - a responder disposed first would have no socket left
        // to send the goodbyes through. Without this the records simply stop being refreshed,
        // and every receiver on the network keeps a cached iTunes_Ctrl_ entry pointing at a port
        // that died with the process. A receiver that resolves a control endpoint it cannot
        // reach is a receiver that greys out its buttons for the next session.
        Services.AudioOutput.AirPlay.DacpControlServer.Shutdown();
        Services.AudioOutput.AirPlay.PtpClock.Shutdown();
        Services.Sharing.MdnsAdvertiser.Shutdown();
        var pendingCts = Interlocked.Exchange(ref _radioSwitchCts, null);
        pendingCts?.Cancel();
        pendingCts?.Dispose();
        _radioStream?.Session.Dispose();
        var (lastMedia, lastMetaHandler) = RetireCurrentMedia();
        if (lastMedia != null && lastMetaHandler != null)
        {
            lastMedia.MetaChanged -= lastMetaHandler;
        }
        lastMedia?.Dispose();
        _radioStream?.Input.Dispose();
        _radioStream = null;
        _player?.Dispose();
        _vlc?.Dispose();
    }
}
