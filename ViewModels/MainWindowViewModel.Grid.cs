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

/// <summary>What the grid shows: the selected view, search, filter, own order, and the empty states.</summary>
internal partial class MainWindowViewModel : ObservableObject, IDisposable
{
    [ObservableProperty]
    private MediaItem? _selectedItem;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoSearchResults), nameof(NoSearchResultsMessage), nameof(ShowEmptyView))]
    // Not persisted across app launches - search is always transient state.
    // Per-view search is stored in _searchTextByView and swapped on sidebar changes.
    private string _searchText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoSearchResults), nameof(ShowEmptyView))]
    private List<MediaItem> _filteredItems = [];

    // The Podcasts view replaces the data grid with its own panel, which renders
    // its own results + empty-state. Its library item count is always 0, so
    // without this guard the grid's "No search results" overlay would light up
    // (and, as a DockPanel sibling, shove the panel sideways) on every podcast
    // search. Gate it to the grid-backed views only.
    public bool ShowNoSearchResults =>
        FilteredItems.Count == 0
        && !string.IsNullOrWhiteSpace(SearchText)
        && SelectedSidebarItem?.ViewConfigKey != "Podcasts";

    public string NoSearchResultsMessage => $"No search results for \"{SearchText}\".";

    /// <summary>
    /// A view holding nothing with no search active - an empty device node, a fresh
    /// playlist, a share still loading. Distinct from "no search results": there is
    /// nothing to un-filter, so the line explains the emptiness instead.
    /// </summary>
    public bool ShowEmptyView =>
        FilteredItems.Count == 0
        && string.IsNullOrWhiteSpace(SearchText)
        && SelectedSidebarItem is not null
        && SelectedSidebarItem.ViewConfigKey is not ("Podcasts" or "Audiobooks");

    public string EmptyViewMessage => DescribeEmptyView(SelectedSidebarItem);

    /// <summary>
    /// The quiet line an empty view shows. Pure so the wording is tested, and phrased
    /// per view because "nothing here" is unhelpful when the reason differs - an empty
    /// iPod wants a different sentence than an empty playlist.
    /// </summary>
    /// <summary>Shown where the tracks would be for an iPod whose disk can't be read - iTunes' own wording.</summary>
    internal const string UnreadableIPodMessage =
        "This iPod appears to be corrupted. You may need to restore it before it can be used. You may also try disconnecting and reconnecting the iPod.";

    /// <summary>
    /// The rows in the order the grid shows them - after a header sort. <see cref="FilteredItems"/> is the
    /// view's own order, before any header sort; anything that plays, scrolls to or picks "the first row"
    /// must use this instead, or a sorted view plays and jumps in the unsorted order.
    /// </summary>
    internal List<MediaItem> DisplayedItems
        => FilteredItemsView is { SortDescriptions.Count: > 0 } view ? view.OfType<MediaItem>().ToList() : FilteredItems;

    /// <summary>True when a header sort other than the list's own order is applied, so a row's place on screen is
    /// not its place in the playlist or on the device - drag-reordering can't work then.</summary>
    internal bool HasHeaderSort
        => FilteredItemsView is { } view && view.SortDescriptions.Any(s =>
               !IsOwnOrderSort(s) && !(view.GroupDescriptions.Count > 0 && s.PropertyPath == _activeViewConfig?.GroupByPath));

    private static DataGridSortDescription OwnOrderSort()
        => DataGridSortDescription.FromPath(nameof(MediaItem.PlaylistPosition), System.ComponentModel.ListSortDirection.Ascending);

    private static bool IsOwnOrderSort(DataGridSortDescription sort)
        => sort.PropertyPath == nameof(MediaItem.PlaylistPosition) && sort.Direction == System.ComponentModel.ListSortDirection.Ascending;

    /// <summary>
    /// Numbers the view's rows in its own order (<see cref="ListViewConfig.OwnOrder"/>). Done every time the view
    /// is shown, not once: a track sits in Music, Favorites and any number of playlists, and holds one number.
    /// </summary>
    private void StampOwnOrder(IEnumerable<MediaItem> inView)
    {
        if (_activeViewConfig?.OwnOrder is not { } own)
        {
            return;
        }
        int n = 1;
        foreach (var item in own(inView))
        {
            item.PlaylistPosition = n++;
        }
    }

    /// <summary>The collection the grid is showing for the active view - change it to change the rows on screen.</summary>
    private ObservableCollection<MediaItem>? LiveSource
        => _activeViewConfig is { } config && _viewCache.TryGetValue(config.Key, out var cached) && ReferenceEquals(cached.View, FilteredItemsView)
            ? cached.Source
            : null;

    internal static string DescribeEmptyView(SidebarItem? view)
    {
        if (view is null)
        {
            return "Nothing to show here.";
        }

        if (view.IsUnreadableDevice)
        {
            return UnreadableIPodMessage;
        }

        var key = view.ViewConfigKey ?? string.Empty;

        if (key.StartsWith("Share:", StringComparison.Ordinal))
        {
            return "This shared library is empty.";
        }

        if (key.EndsWith($":{MediaKind.Podcast}", StringComparison.Ordinal))
        {
            return "No podcasts on this device.";
        }

        if (key.EndsWith($":{MediaKind.Audiobook}", StringComparison.Ordinal))
        {
            return "No audiobooks on this device.";
        }

        if (key.StartsWith("Device:", StringComparison.Ordinal))
        {
            return "No music on this device yet — drag tracks here, or use Sync.";
        }

        if (key.StartsWith("Playlist:", StringComparison.Ordinal))
        {
            return "This playlist is empty — drag songs here to add them.";
        }

        if (view.IsFavorites)
        {
            return "No favorites yet — mark a song with the star to add it.";
        }

        return key switch
        {
            "CdAudio" => "No audio tracks on this disc.",
            "Radio" => "No stations match the current filters.",
            "Music" => "Your library is empty — add a folder in Settings to get started.",
            _ => "Nothing to show here.",
        };
    }

    /// <summary>
    /// The collection view the shared media grid renders, for whichever view is active - flat or
    /// grouped, library or device or radio.
    ///
    /// There were three of these, one per grid, so that switching views never reassigned a grouped
    /// grid's source (a reassignment rebuilds every group expanded, and the saved collapse state was
    /// re-applied a frame later, which is a visible flash). The single grid reassigns on every
    /// switch, and instead applies collapse in the same dispatcher turn as the bind - see
    /// <c>MediaGrid.Bind</c>. The per-view cache below still hands back the same instance for a
    /// re-entered view, so the common case stays a binding no-op regardless.
    /// </summary>
    [ObservableProperty]
    private DataGridCollectionView? _filteredItemsView;

    // Per-view cache of built collection views. A view switch that lands on a key whose cached
    // view is still valid (same library version + same filter signature) reuses it verbatim -
    // no re-filter, no new DataGridCollectionView, and (critically for the grouped grid) no
    // ItemsSource reassignment, so the DataGrid keeps its collapse/scroll state. Invalidated
    // wholesale by bumping _dataVersion on any non-switch ApplyFilter (i.e. anything that
    // actually changed library content, filters, ignored/favorite/playlist membership, sort...).
    private readonly Dictionary<string, CachedFilterView> _viewCache = new(StringComparer.Ordinal);

    private int _dataVersion;

    /// <param name="Source">The live collection the view wraps. Changing it in place updates the grid row by row,
    /// instead of handing it a new list and redrawing every row.</param>
    private sealed record CachedFilterView(List<MediaItem> Items, DataGridCollectionView View, int Version, string Signature, ObservableCollection<MediaItem> Source);

    private IEnumerable<MediaItem> MusicItems => _allItems.Where(i => i.Kind == MediaKind.Music);

    internal Action? ScrollToSelectedRequested;

    internal Func<MediaItem?>? GetScrollAnchor;

    internal Action<MediaItem?>? RestoreScrollAnchor;

    internal Action? PlaylistsChanged;

    /// <summary>
    /// Rebuilds the window's chrome (host visibility, grid columns, context menu) for the
    /// incoming sidebar view. Invoked from OnSelectedSidebarItemChanged BEFORE ApplyFilter
    /// binds the view's source, so rows realize under the right columns the first time.
    /// </summary>
    internal Action<SidebarItem?>? ApplyViewChrome;

    // Per-view search state: each sidebar view remembers its own search text, so
    // typing "rush" while on Music doesn't leak into the iPod view and vice-versa.
    // Switching away saves the current text under the leaving view's key; switching
    // back restores it. _suppressSearchPersist guards the restore so loading a saved
    // text doesn't cascade back as a "user typed this" save.
    private readonly Dictionary<string, string> _searchTextByView = new(StringComparer.Ordinal);

    private bool _suppressSearchPersist;

    partial void OnSearchTextChanged(string value)
    {
        // During a per-view search restore on a view switch (_suppressSearchPersist == true), skip
        // re-filtering here. OnSelectedSidebarItemChanged calls ApplyFilter(fromViewSwitch: true)
        // immediately after, and filtering here would be a non-switch pass that bumps the cache
        // version - forcing every view (Radio included) to rebuild on the next switch, which is
        // exactly the collapse "flash" the cache is meant to kill. Real searches run normally.
        if (!_suppressSearchPersist)
        {
            ApplyFilter();
        }

        if (!_suppressSearchPersist)
        {
            PerViewSearchState.Save(_searchTextByView, SelectedSidebarItem?.ViewConfigKey, value);
        }

        // The Podcasts panel replaces the data grid with its own surface, so the
        // header search box can't filter a grid there. Route it to a debounced
        // PodcastIndex search that renders into the panel's shared feed-list view.
        //
        // Skip while restoring a per-view saved search on a view switch
        // (_suppressSearchPersist): re-running the podcast search would navigate the panel
        // back to the results and push a duplicate nav-stack entry. On a real switch back
        // the panel keeps whatever view the user left it on.
        if (!_suppressSearchPersist && ListViewConfigs.Get(SelectedSidebarItem?.ViewConfigKey)?.Host == ViewHost.PodcastsPanel && Podcasts is not null)
        {
            Podcasts.ApplyHeaderSearch(value);
        }

        // The Audiobooks composite has one search - this box. ApplyFilter above already filtered
        // the library grid through the normal pipeline; the same text also feeds the store's
        // debounced archive.org search, so the grid and the store react together.
        if (!_suppressSearchPersist && ListViewConfigs.Get(SelectedSidebarItem?.ViewConfigKey)?.Host == ViewHost.AudiobooksPanel && Audiobooks is not null)
        {
            Audiobooks.ApplyHeaderSearch(value);
        }
    }

    [RelayCommand]
    private void ClearSearch()
    {
        SearchText = string.Empty;
    }

    /// <summary>
    /// Orders a grid selection by its position in the current view. DataGrid selection
    /// order is CLICK order - burning or queueing a shift-click-upward selection must
    /// not come out backwards. Items absent from the view keep their selection order,
    /// after the in-view ones. Static so tests drive it directly.
    /// </summary>
    internal static List<MediaItem> OrderSelectionByView(IEnumerable<MediaItem> selection, IReadOnlyList<MediaItem> viewOrder)
    {
        var indexByItem = new Dictionary<MediaItem, int>();
        for (int i = 0; i < viewOrder.Count; i++)
        {
            indexByItem.TryAdd(viewOrder[i], i);
        }

        var inView = new List<MediaItem>();
        var strays = new List<MediaItem>();
        foreach (var item in selection)
        {
            if (indexByItem.ContainsKey(item))
            {
                inView.Add(item);
            }
            else
            {
                strays.Add(item);
            }
        }

        inView.Sort((a, b) => indexByItem[a].CompareTo(indexByItem[b]));
        inView.AddRange(strays);
        return inView;
    }

    partial void OnSelectedSidebarItemChanging(SidebarItem? oldValue, SidebarItem? newValue)
    {
        // Fires before SelectedSidebarItem is actually updated. SearchText still reflects
        // the old view, so snapshot it into the per-view dict before the view swap.
        PerViewSearchState.Save(_searchTextByView, oldValue?.ViewConfigKey, SearchText);
    }

    partial void OnSelectedSidebarItemChanged(SidebarItem? value)
    {
        _log.Debug("Sidebar selection changed: ViewKey={ViewKey} Name={Name} _allItems.Count={ItemCount}", value?.ViewConfigKey ?? "<null>", value?.Name ?? "<null>", _allItems.Count);

        // Restore the incoming view's remembered search text. Suppress persistence so
        // this programmatic set doesn't re-save the same value under the NEW key.
        var restored = PerViewSearchState.Restore(_searchTextByView, value?.ViewConfigKey);
        if (restored != SearchText)
        {
            _suppressSearchPersist = true;
            try { SearchText = restored; }
            finally { _suppressSearchPersist = false; }
        }

        StatusBar.ActiveKind = value?.Kind;
        StatusBar.HasGenericStats = value?.Kind == null && value?.ViewConfigKey != null;

        // Resolve the selected device (if this sidebar entry is a portable device view)
        if (value?.ViewConfigKey is { } key && key.StartsWith("Device:"))
        {
            var mountPath = key["Device:".Length..];
            SelectedDevice = _connectedDevices.TryGetValue(mountPath, out var dev) ? dev : null;

            // User actively clicked the device → persist the /.orgz/device identity record.
            // This merges whatever we've detected live with any prior record on the mount,
            // so stock-firmware boots and Rockbox boots accumulate a complete picture over
            // time in a single file that travels with the iPod.
            if (SelectedDevice != null)
            {
                Task.Run(() => DeviceFingerprint.PersistDeviceRecord(SelectedDevice));
            }
        }
        else
        {
            SelectedDevice = null;
        }

        OnPropertyChanged(nameof(ShowCdInfoBar));

        FireAndForget(BuildPlaylistHeaderAsync(value), "playlist header build");

        _activeViewConfig = ListViewConfigs.Get(value?.ViewConfigKey);

        if (!string.IsNullOrEmpty(value?.ViewConfigKey))
        {
            Settings.Set("OrgZ.ActiveView", value.ViewConfigKey);

            // Deferred: a synchronous whole-file write per sidebar click stalls the switch for
            // disk I/O; the in-memory value is what this session reads back.
            Settings.SaveDeferred();
        }

        // The window swaps its chrome now, before the bind below, so the incoming rows realize
        // under the incoming view's columns instead of being laid out twice.
        ApplyViewChrome?.Invoke(value);

        // A view switch changes nothing about content - reuse the target view's cached collection
        // view if it's still valid (same library version + filter signature). This is the path that
        // makes returning to Radio instant and flash-free: the grid's source instance is unchanged,
        // so its row-group collapse state is preserved with no rebuild.
        ApplyFilter(fromViewSwitch: true);

        // Restore selection to the currently playing item if it's in this view
        if (CurrentPlayingItem != null && FilteredItems.Contains(CurrentPlayingItem))
        {
            SelectedItem = CurrentPlayingItem;
        }
        else
        {
            SelectedItem = null;
        }

        UpdateNavigationButtons();

        if (value?.Kind == MediaKind.Radio)
        {
            StatusBar.StationCount = FilteredItems.Count;
        }
    }

    /// <summary>Above this many added or removed rows, one redraw is cheaper than that many row updates.</summary>
    internal const int MaxInPlaceChanges = 2000;

    /// <summary>
    /// Turns <paramref name="shown"/> into <paramref name="wanted"/> by removing and inserting rows, when the rows
    /// they share are in the same order and there aren't too many changes. False - nothing touched - when it
    /// can't, and the caller rebuilds instead. Rows are compared by identity: they are the same objects.
    /// </summary>
    internal static bool UpdateInPlace(ObservableCollection<MediaItem> shown, IReadOnlyList<MediaItem> wanted)
    {
        if (shown.Count == wanted.Count && shown.Select((item, i) => ReferenceEquals(item, wanted[i])).All(same => same))
        {
            return true;
        }

        var wantedSet = new HashSet<MediaItem>(wanted, ReferenceEqualityComparer.Instance);
        var shownSet = new HashSet<MediaItem>(shown, ReferenceEqualityComparer.Instance);
        int removals = shown.Count(i => !wantedSet.Contains(i));
        int additions = wanted.Count(i => !shownSet.Contains(i));
        if (removals + additions > MaxInPlaceChanges)
        {
            return false;
        }
        if (!shown.Where(wantedSet.Contains).SequenceEqual(wanted.Where(shownSet.Contains), ReferenceEqualityComparer.Instance))
        {
            return false;   // reordered: a rebuild is the honest way to show that
        }

        for (int i = shown.Count - 1; i >= 0; i--)
        {
            if (!wantedSet.Contains(shown[i]))
            {
                shown.RemoveAt(i);
            }
        }
        for (int i = 0; i < wanted.Count; i++)
        {
            if (i >= shown.Count || !ReferenceEquals(shown[i], wanted[i]))
            {
                shown.Insert(i, wanted[i]);
            }
        }
        return true;
    }

    /// <summary>Marks a view's cached rows out of date so the next visit rebuilds them. The entry is kept, not
    /// removed, so the rebuild still finds the view's header sort and carries it over.</summary>
    private void InvalidateView(string viewKey)
    {
        if (_viewCache.TryGetValue(viewKey, out var cached))
        {
            _viewCache[viewKey] = cached with { Version = -1 };
        }
    }

    private void ApplyFilter(bool fromViewSwitch = false)
    {
        if (_activeViewConfig == null)
        {
            _log.Debug("ApplyFilter: _activeViewConfig is null — emptying FilteredItems");
            FilteredItems = [];
            UpdateNavigationButtons();
            return;
        }

        // Any NON-switch call means something that affects grid content actually changed:
        // library items, the active filter/search, ignored/favorite/playlist membership, sort.
        // Bump the version so every cached view (including the active one) is now stale and gets
        // rebuilt on next access. A pure view switch changes nothing, so it leaves the version
        // alone and can reuse a still-valid cached view verbatim - the no-rebuild, no-flash path.
        if (!fromViewSwitch)
        {
            _dataVersion++;
        }

        var viewKey = _activeViewConfig.Key;
        var signature = BuildFilterSignature(_activeViewConfig);

        if (_viewCache.TryGetValue(viewKey, out var cached)
            && cached.Version == _dataVersion
            && cached.Signature == signature)
        {
            // Fast path: nothing relevant changed since this view was last built. Reuse the exact
            // same list + DataGridCollectionView. The ItemsSource instance is unchanged, so the
            // assignment is a no-op on the binding and the grid keeps its row-group collapse +
            // scroll state - instant switch, nothing to re-collapse.
            StampOwnOrder(_allItems.Where(_activeViewConfig.BaseFilter));
            FilteredItems = cached.Items;
            FilteredItemsView = cached.View;
            UpdateViewStats(_activeViewConfig, cached.Items);
            UpdateNavigationButtons();
            _log.Debug("ApplyFilter reuse: ViewKey={ViewKey} Filtered={FilteredCount} Version={Version}", viewKey, cached.Items.Count, _dataVersion);
            return;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var startCount = _allItems.Count;

        try
        {
            // Snapshot _allItems up front so a concurrent mutation (background scan,
            // file watcher, anything that AddRange's during render) can't throw
            // InvalidOperationException("Collection was modified") halfway through the
            // pipeline. _allItems should be UI-thread-only by convention, but the cost
            // of a snapshot is one array allocation - cheap insurance against the kind
            // of all-tabs-go-empty bug we're chasing.
            var snapshot = _allItems.ToArray();
            var inView = snapshot.Where(_activeViewConfig.BaseFilter).ToList();
            StampOwnOrder(inView);
            IEnumerable<MediaItem> items = inView;

            // Unchecked tracks are NOT hidden - iTunes leaves them in place, greyed by their
            // empty tick, so you can see and re-check them. They're skipped by play-through
            // and sync instead (see PlaybackContext and the sync gates).

            // Radio-specific filters
            if (_activeViewConfig.ShowRadioFilterPanel)
            {
                if (SelectedCountry != "All")
                {
                    items = items.Where(s =>
                        (s.Country?.Equals(SelectedCountry, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (s.CountryCode?.Equals(SelectedCountry, StringComparison.OrdinalIgnoreCase) ?? false));
                }

                if (SelectedGenre != "All")
                {
                    items = items.Where(s =>
                        string.Equals(s.Tags, SelectedGenre, StringComparison.OrdinalIgnoreCase));
                }
            }

            // Search text filter
            var searchText = SearchText?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(searchText))
            {
                var search = searchText;
                items = items.Where(item => _activeViewConfig.SearchFilter(item, search));
            }

            // Optional view-defined sort (e.g., playlist track order)
            if (_activeViewConfig.Sorter != null)
            {
                items = _activeViewConfig.Sorter(items);
            }

            var list = items.ToList();

            // The same view with the same filter: keep the grid's rows and change them in place. Handing
            // the grid a new list redraws every row - 31,000 on a full iPod - which is the blank blink, and
            // a sync triggered it after every playlist even when nothing on screen had changed.
            if (_viewCache.TryGetValue(viewKey, out var previous)
                && previous.Signature == signature
                && UpdateInPlace(previous.Source, list))
            {
                FilteredItems = list;
                _viewCache[viewKey] = previous with { Items = list, Version = _dataVersion };
                FilteredItemsView = previous.View;
                UpdateViewStats(_activeViewConfig, list);
                UpdateNavigationButtons();
                sw.Stop();
                _log.Debug("ApplyFilter in place: ViewKey={ViewKey} Filtered={FilteredCount} Version={Version} Elapsed={ElapsedMs}ms", viewKey, list.Count, _dataVersion, sw.ElapsedMilliseconds);
                return;
            }

            FilteredItems = list;

            // Build the DataGridCollectionView wrapper. If the view config asks for grouping,
            // wire it up so Avalonia's DataGrid renders collapsible group headers, and add a
            // matching SortDescription so the group headers appear in alphabetical order
            // (otherwise DataGridCollectionView falls back to insertion order, which means
            // the first-seen genre wins the top slot regardless of name).
            var source = new ObservableCollection<MediaItem>(list);
            var view = new DataGridCollectionView(source);

            if (_activeViewConfig.GroupByPath != null)
            {
                view.GroupDescriptions.Add(new DataGridPathGroupDescription(_activeViewConfig.GroupByPath));
            }

            // A header sort lives on the view, so a rebuilt view would silently drop it - which made sorting
            // look like it worked only sometimes. Carry it over; it already holds the group sort when grouped.
            if (_viewCache.TryGetValue(viewKey, out var prior) && prior.View.SortDescriptions.Count > 0)
            {
                foreach (var sort in prior.View.SortDescriptions)
                {
                    view.SortDescriptions.Add(sort);
                }
            }
            else if (_activeViewConfig.GroupByPath != null)
            {
                view.SortDescriptions.Add(DataGridSortDescription.FromPath(
                    _activeViewConfig.GroupByPath,
                    System.ComponentModel.ListSortDirection.Ascending));
            }
            else if (_activeViewConfig.OwnOrder != null)
            {
                view.SortDescriptions.Add(OwnOrderSort());
            }

            _viewCache[viewKey] = new CachedFilterView(list, view, _dataVersion, signature, source);
            FilteredItemsView = view;

            UpdateViewStats(_activeViewConfig, list);
            UpdateNavigationButtons();

            sw.Stop();
            _log.Debug("ApplyFilter build: ViewKey={ViewKey} _allItems={AllCount} Filtered={FilteredCount} Version={Version} Elapsed={ElapsedMs}ms", viewKey, startCount, list.Count, _dataVersion, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            // Don't leave the UI in a broken state. Log loudly, then empty FilteredItems
            // so the user sees a clean (empty) grid instead of stale/garbage rows. The
            // exception is the actual diagnostic - DO NOT swallow without surfacing. Drop any
            // cached entry for this key so the next attempt rebuilds from scratch.
            _log.Error(ex, "ApplyFilter threw: ViewKey={ViewKey} _allItems={AllCount} Elapsed={ElapsedMs}ms", viewKey, startCount, sw.ElapsedMilliseconds);
            _viewCache.Remove(viewKey);
            FilteredItems = [];
            FilteredItemsView = new DataGridCollectionView(FilteredItems);
            UpdateNavigationButtons();
        }
    }

    /// <summary>
    /// The filter inputs that, when unchanged, make a cached view reusable. Search applies to
    /// every view; country/genre only narrow Radio, so they're only part of its signature.
    /// Library content changes are tracked separately via <see cref="_dataVersion"/>.
    /// </summary>
    private string BuildFilterSignature(ListViewConfig config)
    {
        var search = SearchText?.Trim() ?? string.Empty;
        return config.ShowRadioFilterPanel
            ? string.Join("", search, SelectedCountry, SelectedGenre)
            : search;
    }

    /// <summary>Status-bar / footer stats for the active view. Shared by the build and reuse paths.</summary>
    private void UpdateViewStats(ListViewConfig config, List<MediaItem> items)
    {
        // Radio station count in the status bar
        if (config.ShowRadioFilterPanel)
        {
            UI(() => StatusBar.StationCount = items.Count);
        }

        // Generic status bar for non-Music/Radio views
        if (StatusBar.HasGenericStats)
        {
            UpdateGenericStatusBar();
        }

        // Music view: the footer summary reflects the current search/filter, not whole-library
        // totals (UpdateData). With no search active the filtered set is the full library.
        if (StatusBar.ActiveKind == MediaKind.Music)
        {
            var songs = items.Count;
            var duration = TimeSpan.FromTicks(items.Sum(i => i.Duration?.Ticks ?? 0));
            var size = items.Sum(i => i.FileSize ?? 0L);
            UI(() =>
            {
                StatusBar.TotalSongs = songs;
                StatusBar.TotalDuration = duration;
                StatusBar.TotalFileSize = size;
            });
        }
    }
}
