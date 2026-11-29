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

/// <summary>Playlists: CRUD, ordering, import/export, and the playlist header.</summary>
internal partial class MainWindowViewModel
{
    // Header bar shown above the grid on playlist / Favorites views (mosaic + name +
    // stats + Burn). Rebuilt by BuildPlaylistHeaderAsync on every view switch.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPlaylistHeader))]
    private PlaylistHeaderInfo? _currentPlaylistHeader;

    public bool ShowPlaylistHeader => CurrentPlaylistHeader != null;

    /// <summary>Roots of the playlist tree: Favorites, then virtual folders, then root playlists.
    /// New playlists/folders come from the File menu and the sidebar's context menu.</summary>
    internal ObservableCollection<SidebarItem> PlaylistItems { get; } =
    [
        new() { Name = "Favorites", Icon = "fa-solid fa-star", Category = "PLAYLISTS", IsEnabled = true, IsFavorites = true, ViewConfigKey = "Favorites" },
    ];

    /// <summary>
    /// Rebuilds the sidebar's playlists from the database. The docs screenshot harness writes
    /// playlists to its own scratch database and calls this, so the shots go through the same
    /// path the app does rather than a parallel fake.
    /// </summary>
    internal void ReloadPlaylistsForScreenshots() => LoadPlaylistSidebarItems();

    /// <summary>Folders the user created that are still empty; folders with playlists in them
    /// re-derive from the files' #ORGZ-FOLDER directives on every load.</summary>
    private const string PlaylistFoldersKey = "OrgZ.Playlists.Folders";

    /// <summary>Folders the user has closed. Folders are open by default, so only the closed ones
    /// are stored.</summary>
    private const string CollapsedPlaylistFoldersKey = "OrgZ.Playlists.CollapsedFolders";

    /// <summary>How the sidebar orders playlists: "Name" (the default) or "Year".</summary>
    private const string PlaylistSortKey = "OrgZ.Playlists.SortBy";

    /// <summary>True when the sidebar lists playlists by year instead of by name.</summary>
    internal bool PlaylistsSortedByYear => string.Equals(Settings.Get<string>(PlaylistSortKey, "Name"), "Year", StringComparison.Ordinal);

    /// <summary>Switches the sidebar between name and year order, and remembers the choice.</summary>
    internal void SetPlaylistSort(bool byYear)
    {
        if (byYear == PlaylistsSortedByYear)
        {
            return;
        }
        Settings.Set(PlaylistSortKey, byYear ? "Year" : "Name");
        Settings.SaveDeferred();
        LoadPlaylistSidebarItems();
    }

    /// <summary>
    /// Playlists in sidebar order. By name: as given, which is the library's name order. By year:
    /// oldest first, playlists without a year after all the ones with one, and ties by name.
    /// Folders are placed separately and always come first at each level.
    /// </summary>
    internal static List<Playlist> OrderPlaylists(IEnumerable<Playlist> playlists, bool byYear)
        => byYear
            ? playlists.OrderBy(p => p.Year is null).ThenBy(p => p.Year).ThenBy(p => p.Name, StringComparer.Ordinal).ToList()
            : playlists.ToList();

    private void LoadPlaylistSidebarItems()
    {
        // Rebuild after Favorites (index 0): the folders are derived state, so patching the
        // tree in place would mean diffing it. Selection is keyed and restored by the caller.
        while (PlaylistItems.Count > 1)
        {
            PlaylistItems.RemoveAt(PlaylistItems.Count - 1);
        }

        var playlists = OrderPlaylists(PlaylistStore.LoadAllPlaylists(), PlaylistsSortedByYear);

        // Every folder anything references, saved empties included. SortedSet gives "A" before
        // "A/B" before "B", which is exactly creation order for nested nodes.
        var folderPaths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var saved in Settings.Get<List<string>>(PlaylistFoldersKey, []) ?? [])
        {
            var normalized = PlaylistFolderSync.NormalizeFolder(saved);
            if (normalized.Length > 0)
            {
                folderPaths.Add(normalized);
            }
        }
        foreach (var playlist in playlists)
        {
            var normalized = PlaylistFolderSync.NormalizeFolder(playlist.Folder);
            if (normalized.Length > 0)
            {
                folderPaths.Add(normalized);
            }
        }

        var nodesByPath = new Dictionary<string, SidebarItem>(StringComparer.OrdinalIgnoreCase);
        var collapsed = new HashSet<string>(SavedCollapsedPlaylistFolders(), StringComparer.OrdinalIgnoreCase);

        SidebarItem NodeFor(string path)
        {
            if (nodesByPath.TryGetValue(path, out var existing))
            {
                return existing;
            }

            var slash = path.LastIndexOf('/');
            var node = new SidebarItem
            {
                Name = slash < 0 ? path : path[(slash + 1)..],
                Icon = "fa-solid fa-folder",
                Category = "PLAYLISTS",
                IsEnabled = true,
                IsPlaylistFolder = true,
                FolderPath = path,
                ViewConfigKey = $"PlaylistFolder:{path}",
                IsExpanded = !collapsed.Contains(path),
            };
            node.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SidebarItem.IsExpanded))
                {
                    SaveCollapsedPlaylistFolders(WithFolderExpanded(SavedCollapsedPlaylistFolders(), node.FolderPath, node.IsExpanded));
                }
            };
            nodesByPath[path] = node;

            if (slash < 0)
            {
                PlaylistItems.Add(node);
            }
            else
            {
                NodeFor(path[..slash]).Children.Add(node);
            }

            return node;
        }

        // Folders first at every level (they're added before any playlist), playlists after
        // in the name order LoadAllPlaylists already gives.
        foreach (var path in folderPaths)
        {
            NodeFor(path);
        }

        foreach (var playlist in playlists)
        {
            var key = $"Playlist:{playlist.Id}";
            var trackIds = PlaylistStore.GetPlaylistTrackIds(playlist.Id);
            ListViewConfigs.Register(key, ListViewConfigs.BuildPlaylistConfig(playlist.Id, trackIds));

            var folder = PlaylistFolderSync.NormalizeFolder(playlist.Folder);
            var row = new SidebarItem
            {
                Name = playlist.Name,
                Icon = "fa-solid fa-list-ul",
                Category = "PLAYLISTS",
                IsEnabled = true,
                ViewConfigKey = key,
                PlaylistId = playlist.Id,
                FolderPath = folder,
            };

            if (folder.Length == 0)
            {
                PlaylistItems.Add(row);
            }
            else
            {
                NodeFor(folder).Children.Add(row);
            }
        }
    }

    /// <summary>Depth-first walk of the playlist tree: Favorites, folders, and playlist rows.</summary>
    internal IEnumerable<SidebarItem> FlattenedPlaylistItems()
    {
        static IEnumerable<SidebarItem> Walk(IEnumerable<SidebarItem> items)
        {
            foreach (var item in items)
            {
                yield return item;
                foreach (var child in Walk(item.Children))
                {
                    yield return child;
                }
            }
        }

        return Walk(PlaylistItems);
    }

    private static List<string> SavedPlaylistFolders() =>
        Settings.Get<List<string>>(PlaylistFoldersKey, []) ?? [];

    private static void SavePlaylistFolders(IEnumerable<string> folders)
    {
        Settings.Set(PlaylistFoldersKey, folders
            .Select(PlaylistFolderSync.NormalizeFolder)
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList());
        Settings.SaveDeferred();
    }

    private static List<string> SavedCollapsedPlaylistFolders() =>
        Settings.Get<List<string>>(CollapsedPlaylistFoldersKey, []) ?? [];

    private static void SaveCollapsedPlaylistFolders(IEnumerable<string> folders)
    {
        Settings.Set(CollapsedPlaylistFoldersKey, folders.ToList());
        Settings.SaveDeferred();
    }

    /// <summary>The collapsed-folder list after <paramref name="path"/> is opened or closed:
    /// normalized, without duplicates, sorted.</summary>
    internal static List<string> WithFolderExpanded(IEnumerable<string> collapsed, string path, bool expanded)
    {
        var target = PlaylistFolderSync.NormalizeFolder(path);
        var set = new SortedSet<string>(collapsed.Select(PlaylistFolderSync.NormalizeFolder).Where(f => f.Length > 0), StringComparer.OrdinalIgnoreCase);
        if (target.Length > 0)
        {
            if (expanded)
            {
                set.Remove(target);
            }
            else
            {
                set.Add(target);
            }
        }
        return set.ToList();
    }

    [RelayCommand]
    internal Task CreatePlaylist() => CreatePlaylistInFolderAsync(null);

    internal async Task CreatePlaylistInFolderAsync(string? folder)
    {
        var dialog = new Views.PlaylistNameDialog();
        var result = await dialog.ShowDialog<string?>(_window);

        if (string.IsNullOrWhiteSpace(result))
        {
            return;
        }

        var id = PlaylistStore.CreatePlaylist(result.Trim(), folder: PlaylistFolderSync.NormalizeFolder(folder));
        ExportPlaylistFile(id);
        LoadPlaylistSidebarItems();
        PlaylistsChanged?.Invoke();

        // Navigate to the new playlist
        var newItem = FlattenedPlaylistItems().FirstOrDefault(i => i.PlaylistId == id);
        if (newItem != null)
        {
            SelectedSidebarItem = newItem;
        }
    }

    [RelayCommand]
    internal Task CreatePlaylistFolder() => CreatePlaylistFolderInAsync(null);

    internal async Task CreatePlaylistFolderInAsync(string? parent)
    {
        var dialog = new Views.PlaylistNameDialog(null, title: "New Folder", prompt: "Folder name:");
        var result = await dialog.ShowDialog<string?>(_window);

        if (string.IsNullOrWhiteSpace(result))
        {
            return;
        }

        var name = PlaylistFolderSync.NormalizeFolder(result);
        if (name.Length == 0)
        {
            return;
        }

        var path = PlaylistFolderSync.NormalizeFolder(
            string.IsNullOrEmpty(parent) ? name : parent + "/" + name);

        var folders = SavedPlaylistFolders();
        folders.Add(path);
        SavePlaylistFolders(folders);
        LoadPlaylistSidebarItems();
    }

    internal async Task RenamePlaylistFolder(SidebarItem? folderNode)
    {
        if (folderNode is not { IsPlaylistFolder: true })
        {
            return;
        }

        var dialog = new Views.PlaylistNameDialog(folderNode.Name, title: "Rename Folder", prompt: "Folder name:");
        var result = await dialog.ShowDialog<string?>(_window);

        if (string.IsNullOrWhiteSpace(result))
        {
            return;
        }

        var oldPath = folderNode.FolderPath;
        var slash = oldPath.LastIndexOf('/');
        var newPath = PlaylistFolderSync.NormalizeFolder(slash < 0 ? result : oldPath[..(slash + 1)] + result);

        if (newPath.Length == 0 || string.Equals(newPath, oldPath, StringComparison.Ordinal))
        {
            return;
        }

        RewritePlaylistFolderPaths(oldPath, newPath);
    }

    /// <summary>Deletes the folder (and any subfolders); the playlists inside move to the root.
    /// The .m3u8 files were never anywhere else, so nothing on disk is deleted.</summary>
    internal void DeletePlaylistFolder(SidebarItem? folderNode)
    {
        if (folderNode is not { IsPlaylistFolder: true })
        {
            return;
        }

        RewritePlaylistFolderPaths(folderNode.FolderPath, null);
    }

    /// <summary>
    /// Get Info for a playlist. Folder and Year are what its file carries, so they are the ones that
    /// can be changed here; saving writes the file.
    /// </summary>
    internal async Task ShowPlaylistInfo(SidebarItem? item)
    {
        if (item?.PlaylistId is not int id)
        {
            return;
        }

        var playlist = PlaylistStore.LoadAllPlaylists().FirstOrDefault(p => p.Id == id);
        if (playlist is null)
        {
            return;
        }

        var tracks = GetPlaylistMediaItems(id);
        var info = new Views.PlaylistInfoDialog.Info(
            Name: playlist.Name,
            Folder: PlaylistFolderSync.NormalizeFolder(playlist.Folder),
            Year: playlist.Year,
            Songs: $"{tracks.Count:N0}",
            Time: FormatPlaylistDuration(TimeSpan.FromTicks(tracks.Sum(t => t.Duration?.Ticks ?? 0))),
            Size: FormatHelper.FormatFileSize(tracks.Sum(t => t.FileSize ?? 0)),
            Source: playlist.Source,
            File: playlist.SourcePath,
            Created: playlist.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            Modified: playlist.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));

        var edit = await new Views.PlaylistInfoDialog(info).ShowDialog<Views.PlaylistInfoEdit?>(_window);
        if (edit is null)
        {
            return;
        }

        bool changed = false;
        if (!string.Equals(edit.Folder, info.Folder, StringComparison.Ordinal))
        {
            PlaylistStore.SetPlaylistFolder(id, edit.Folder);
            changed = true;
        }
        if (edit.Year != playlist.Year)
        {
            PlaylistStore.SetPlaylistYear(id, edit.Year);
            changed = true;
        }
        if (!changed)
        {
            return;
        }

        ExportPlaylistFile(id);
        LoadPlaylistSidebarItems();
        PlaylistsChanged?.Invoke();
    }

    /// <summary>Copy to Play Order is offered for the playlist on screen, while a header sort is applied to it.</summary>
    internal bool CanCopyToPlayOrder(SidebarItem? item)
        => item?.PlaylistId is int id && _activeViewConfig?.PlaylistId == id && HasHeaderSort;

    /// <summary>
    /// Makes the playlist's play order the order it is shown in now (iTunes' Copy to Play Order), and writes the
    /// file. Tracks a search is hiding keep their places after the shown ones, in their old order.
    /// </summary>
    internal void CopyToPlayOrder(SidebarItem? item)
    {
        if (!CanCopyToPlayOrder(item) || item?.PlaylistId is not int playlistId)
        {
            return;
        }

        var shown = DisplayedItems.Select(i => i.Id).ToList();
        var shownSet = shown.ToHashSet(StringComparer.Ordinal);
        var order = shown.Concat(PlaylistStore.GetPlaylistTrackIds(playlistId).Where(id => !shownSet.Contains(id))).ToList();

        PlaylistStore.ReorderPlaylistTracks(playlistId, order);
        ExportPlaylistFile(playlistId);

        var key = $"Playlist:{playlistId}";
        ListViewConfigs.Register(key, ListViewConfigs.BuildPlaylistConfig(playlistId, order));
        _activeViewConfig = ListViewConfigs.Get(key);

        // Back to the play order - which is now this order - with the play column's arrow showing.
        if (FilteredItemsView is { } view)
        {
            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(OwnOrderSort());
        }
        ApplyFilter();
    }

    internal void MovePlaylistToFolder(SidebarItem? playlistItem, string? folder)
    {
        if (playlistItem?.PlaylistId is not int id)
        {
            return;
        }

        var target = PlaylistFolderSync.NormalizeFolder(folder);
        if (string.Equals(target, playlistItem.FolderPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        PlaylistStore.SetPlaylistFolder(id, target);
        ExportPlaylistFile(id);
        LoadPlaylistSidebarItems();
        PlaylistsChanged?.Invoke();
    }

    /// <summary>
    /// Renames (<paramref name="newPath"/> set) or dissolves (<paramref name="newPath"/> null) a
    /// folder subtree, updating every playlist under it, its file, and the saved empty folders.
    /// </summary>
    private void RewritePlaylistFolderPaths(string oldPath, string? newPath)
    {
        var prefix = oldPath + "/";

        string? Map(string current)
        {
            var isSelf = string.Equals(current, oldPath, StringComparison.OrdinalIgnoreCase);
            if (!isSelf && !current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return current;
            }

            if (newPath is null)
            {
                return null;
            }

            return isSelf ? newPath : newPath + current[oldPath.Length..];
        }

        foreach (var playlist in PlaylistStore.LoadAllPlaylists())
        {
            var folder = PlaylistFolderSync.NormalizeFolder(playlist.Folder);
            if (folder.Length == 0)
            {
                continue;
            }

            var target = Map(folder) ?? string.Empty;
            if (!string.Equals(target, folder, StringComparison.Ordinal))
            {
                PlaylistStore.SetPlaylistFolder(playlist.Id, target);
                ExportPlaylistFile(playlist.Id);
            }
        }

        SavePlaylistFolders(SavedPlaylistFolders()
            .Select(f => Map(PlaylistFolderSync.NormalizeFolder(f)))
            .Where(f => !string.IsNullOrEmpty(f))
            .Select(f => f!));

        // A renamed folder stays closed if it was; a deleted one is forgotten.
        SaveCollapsedPlaylistFolders(SavedCollapsedPlaylistFolders()
            .Select(f => Map(PlaylistFolderSync.NormalizeFolder(f)))
            .Where(f => !string.IsNullOrEmpty(f))
            .Select(f => f!)
            .Distinct(StringComparer.OrdinalIgnoreCase));

        LoadPlaylistSidebarItems();
        PlaylistsChanged?.Invoke();
    }

    internal async Task RenamePlaylist(SidebarItem? item)
    {
        if (item?.PlaylistId == null)
        {
            return;
        }

        var dialog = new Views.PlaylistNameDialog(item.Name);
        var result = await dialog.ShowDialog<string?>(_window);

        if (string.IsNullOrWhiteSpace(result))
        {
            return;
        }

        var previousName = item.Name;
        PlaylistStore.RenamePlaylist(item.PlaylistId.Value, result.Trim());
        if (!string.Equals(previousName, result.Trim(), StringComparison.Ordinal))
        {
            PlaylistFolderSync.Delete(App.FolderPath, previousName);
            PlaylistStore.SetPlaylistSourcePath(item.PlaylistId.Value, string.Empty);
        }
        ExportPlaylistFile(item.PlaylistId.Value);
        LoadPlaylistSidebarItems();
        PlaylistsChanged?.Invoke();
    }

    [RelayCommand]
    internal async Task ImportPlaylist()
    {
        var files = await _window.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "Import Playlist",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new Avalonia.Platform.Storage.FilePickerFileType("Playlist Files") { Patterns = ["*.m3u", "*.m3u8", "*.pls", "*.xspf"] },
                new Avalonia.Platform.Storage.FilePickerFileType("All Files") { Patterns = ["*"] }
            ]
        });

        if (files.Count == 0)
        {
            return;
        }

        var filePath = files[0].Path.LocalPath;
        var result = PlaylistImporter.Import(filePath);
        if (result.TrackPaths.Count == 0)
        {
            return;
        }

        // Match tracks to library by file path
        var libraryLookup = _allItems
            .Where(i => i.FilePath != null)
            .GroupBy(i => i.FilePath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var matched = new List<MediaItem>();
        var unmatched = new List<string>();

        foreach (var path in result.TrackPaths)
        {
            if (libraryLookup.TryGetValue(path, out var item))
            {
                matched.Add(item);
            }
            else if (File.Exists(path) && FileScanner.IsSupportedExtension(path))
            {
                unmatched.Add(path);
            }
        }

        // If there are unmatched tracks that exist on disk, offer to copy them
        if (unmatched.Count > 0)
        {
            var copyDialog = new Views.ConfirmDialog(
                "Copy to Library",
                $"{unmatched.Count} track(s) are not in your library but exist on disk.\n\nCopy them to your music folder?",
                "Copy");
            var doCopy = await copyDialog.ShowDialog<bool>(_window);

            if (doCopy)
            {
                // Copy + analyze + upsert off the UI thread - importing a playlist's worth
                // of tracks is seconds of file I/O and TagLib work per track, and it used
                // to run inline on the dispatcher. Only the _allItems join comes back.
                var imported = await Task.Run(() =>
                {
                    var results = new List<MediaItem>();
                    foreach (var sourcePath in unmatched)
                    {
                        var destPath = Path.Combine(App.FolderPath, Path.GetFileName(sourcePath));
                        try
                        {
                            if (!File.Exists(destPath))
                            {
                                File.Copy(sourcePath, destPath);
                            }

                            var newItem = FileScanner.CreateMediaItemFromPath(destPath);
                            if (newItem != null)
                            {
                                AudioFileAnalyzer.AnalyzeFile(newItem);
                                results.Add(newItem);
                            }
                        }
                        catch (Exception ex)
                        {
                            _log.Warning(ex, "Failed to copy {Source} into the library", sourcePath);
                        }
                    }

                    MediaCache.UpsertMusicBatch(results);
                    return results;
                });

                foreach (var newItem in imported)
                {
                    _allItems.Add(newItem);
                    matched.Add(newItem);
                }

                _log.Information("Copied {Count} track(s) into the library", imported.Count);
            }
        }

        if (matched.Count == 0)
        {
            return;
        }

        // Ask for playlist name
        var name = !string.IsNullOrWhiteSpace(result.Name) ? result.Name : Path.GetFileNameWithoutExtension(filePath);
        var nameDialog = new Views.PlaylistNameDialog(name);
        var chosenName = await nameDialog.ShowDialog<string?>(_window);
        if (string.IsNullOrWhiteSpace(chosenName))
        {
            return;
        }

        var importSource = Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".m3u8" => "M3U8",
            ".m3u"  => "M3U",
            ".pls"  => "PLS",
            ".xspf" => "XSPF",
            _       => "Imported",
        };
        var playlistId = PlaylistStore.CreatePlaylist(chosenName.Trim(), importSource);
        foreach (var track in matched)
        {
            PlaylistStore.AddTrackToPlaylist(playlistId, track.Id);
        }

        ExportPlaylistFile(playlistId);

        LoadPlaylistSidebarItems();
        PlaylistsChanged?.Invoke();

        var newPlaylistItem = PlaylistItems.FirstOrDefault(i => i.PlaylistId == playlistId);
        if (newPlaylistItem != null)
        {
            SelectedSidebarItem = newPlaylistItem;
        }
    }

    /// <summary>
    /// Writes a playlist out to the music folder. Discovered playlists are rewritten in place;
    /// the rest land in the root as &lt;name&gt;.m3u8. Never throws - a read-only or missing
    /// music folder must not break the edit that triggered it.
    /// </summary>
    private void ExportPlaylistFile(int playlistId)
    {
        if (string.IsNullOrEmpty(App.FolderPath))
        {
            return;
        }

        try
        {
            var playlist = PlaylistStore.LoadAllPlaylists().FirstOrDefault(p => p.Id == playlistId);
            if (playlist is null)
            {
                return;
            }

            var tracks = GetPlaylistMediaItems(playlistId);
            var target = string.IsNullOrEmpty(playlist.SourcePath)
                ? PlaylistFolderSync.PathFor(App.FolderPath, playlist.Name)
                : playlist.SourcePath;

            // Everything the file carries goes back into it: a rewrite that dropped a directive would
            // lose it on the next reorder, rename or folder move.
            PlaylistFolderSync.WriteTo(target, App.FolderPath, playlist.Name, tracks, playlist.Folder, playlist.Year);

            // Claim the file, or the next scan discovers it as a playlist OrgZ has never seen
            // and adds a second row for it.
            if (!string.Equals(playlist.SourcePath, target, StringComparison.OrdinalIgnoreCase))
            {
                PlaylistStore.SetPlaylistSourcePath(playlistId, target);
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not write the playlist file for {PlaylistId}", playlistId);
        }
    }

    /// <summary>
    /// Rewrites Favorites.m3u8 from the favourite flags. Write-only - the file is never read
    /// back, so the flags stay the single source of truth.
    /// </summary>
    internal void ExportFavoritesFile()
    {
        if (string.IsNullOrEmpty(App.FolderPath))
        {
            return;
        }

        try
        {
            var favorites = _allItems
                .Where(i => i.IsFavorite && IsLocalLibraryFile(i))
                .ToList();

            PlaylistFolderSync.Write(App.FolderPath, PlaylistFolderSync.FavoritesName, favorites);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not write Favorites.m3u8");
        }
    }

    /// <summary>
    /// Marks a whole selection as favourite - the drop-on-the-star gesture. Already-favourite
    /// tracks are left alone rather than toggled off, so dropping a mixed selection adds them
    /// all instead of inverting each one.
    /// </summary>
    internal void FavoriteTracks(IReadOnlyList<MediaItem> items)
    {
        var added = 0;

        foreach (var item in items.Where(i => !i.IsFavorite))
        {
            ToggleFavorite(item);
            added++;
        }

        if (added > 0)
        {
            UpdateMainStatus(added == 1 ? "Added 1 track to Favorites." : $"Added {added} tracks to Favorites.");
        }
    }

    internal List<MediaItem> GetPlaylistMediaItems(int playlistId, Dictionary<string, MediaItem>? lookup = null)
    {
        var trackIds = PlaylistStore.GetPlaylistTrackIds(playlistId);
        // Callers on a background thread must pass a lookup built via BuildItemLookup() on the
        // UI thread; the null-default path enumerates _allItems here and is only safe on the UI thread.
        lookup ??= BuildItemLookup();
        return trackIds.Where(lookup.ContainsKey).Select(id => lookup[id]).ToList();
    }

    /// <summary>
    /// A snapshot id→item map of the library. Must be built on the UI thread: it enumerates the
    /// UI-bound <c>_allItems</c>, and reading an ObservableCollection from a threadpool thread
    /// while the UI may be mutating it throws "collection was modified". Pass the result into any
    /// <see cref="GetPlaylistMediaItems"/> call that runs inside a <see cref="Task.Run"/>.
    /// </summary>
    private Dictionary<string, MediaItem> BuildItemLookup()
        => _allItems.Where(i => i.FilePath != null).ToDictionary(i => i.Id);

    /// <summary>
    /// Whether the item is already on the device (by artist+title) - the Sync submenu greys out
    /// such a device, the same "already there, adding is a no-op" cue the Add-to-Playlist submenu
    /// gives for the current playlist.
    /// </summary>
    /// <summary>
    /// The favorites that can actually be burned or synced: favorited MUSIC with a local file.
    /// Burn, sync-plan, mirror-prune and the playlist header each spelled this predicate out,
    /// so a change to what "syncable favorite" means (audiobooks? shared tracks?) had to be
    /// made five times or the four surfaces would quietly disagree about the same playlist.
    /// </summary>
    private List<MediaItem> FavoriteMusicFiles()
        => _allItems.Where(i => i.IsFavorite && i.Kind == MediaKind.Music && !string.IsNullOrEmpty(i.FilePath)).ToList();

    internal static string SanitizeFileName(string name) => Helpers.SafeName.For(name, Helpers.SafeName.Style.Replace);

    internal async Task ExportPlaylist(SidebarItem item, string format)
    {
        if (!item.PlaylistId.HasValue)
        {
            return;
        }

        var tracks = GetPlaylistMediaItems(item.PlaylistId.Value);
        if (tracks.Count == 0)
        {
            return;
        }

        var extension = format switch
        {
            "M3U8" => "m3u8",
            "PLS" => "pls",
            "XSPF" => "xspf",
            _ => "m3u8"
        };

        var file = await _window.StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = $"Export Playlist — {item.Name}",
            SuggestedFileName = $"{item.Name}.{extension}",
            FileTypeChoices =
            [
                new Avalonia.Platform.Storage.FilePickerFileType(format) { Patterns = [$"*.{extension}"] }
            ]
        });

        if (file == null)
        {
            return;
        }

        var path = file.Path.LocalPath;

        switch (format)
        {
            case "M3U8":
            {
                PlaylistExporter.ExportM3U8(path, item.Name, tracks);
                break;
            }

            case "PLS":
            {
                PlaylistExporter.ExportPLS(path, item.Name, tracks);
                break;
            }

            case "XSPF":
            {
                PlaylistExporter.ExportXSPF(path, item.Name, tracks);
                break;
            }
        }
    }

    internal async Task DeletePlaylist(SidebarItem? item)
    {
        if (item?.PlaylistId == null)
        {
            return;
        }

        var dialog = new Views.ConfirmDialog("Delete Playlist", $"Delete playlist \"{item.Name}\"?\n\nThis cannot be undone.", "Delete");
        var ok = await dialog.ShowDialog<bool>(_window);
        if (!ok)
        {
            return;
        }

        var key = item.ViewConfigKey;
        PlaylistStore.DeletePlaylist(item.PlaylistId.Value);
        PlaylistFolderSync.Delete(App.FolderPath, item.Name);
        ListViewConfigs.Remove(key);

        // Navigate away if we're viewing the deleted playlist
        if (SelectedSidebarItem == item)
        {
            SelectedSidebarItem = PlaylistItems.FirstOrDefault(i => i.IsFavorites) ?? LibraryItems[0];
        }

        PlaylistItems.Remove(item);
        PlaylistsChanged?.Invoke();
    }

    /// <summary>Adds a whole selection to a playlist in view order, refreshing the config once.</summary>
    internal void AddTracksToPlaylist(int playlistId, IReadOnlyList<MediaItem> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        for (int i = 0; i < items.Count - 1; i++)
        {
            PlaylistStore.AddTrackToPlaylist(playlistId, items[i].Id);
        }

        // The last add goes through the singular path so the config refresh,
        // view-cache invalidation, and live-view re-filter run exactly once.
        AddTrackToPlaylist(playlistId, items[^1]);
    }

    internal void AddTrackToPlaylist(int playlistId, MediaItem item)
    {
        PlaylistStore.AddTrackToPlaylist(playlistId, item.Id);
        ExportPlaylistFile(playlistId);

        // Refresh the playlist's config with updated track IDs
        var key = $"Playlist:{playlistId}";
        var trackIds = PlaylistStore.GetPlaylistTrackIds(playlistId);
        ListViewConfigs.Register(key, ListViewConfigs.BuildPlaylistConfig(playlistId, trackIds));

        // Kill the playlist's cached view: a view SWITCH never bumps the data version, so without
        // this a playlist cached while empty is served verbatim on the next visit - header counting
        // its real tracks over an empty grid.
        _viewCache.Remove(key);

        // Refresh view if currently viewing this playlist
        if (SelectedSidebarItem?.ViewConfigKey == key)
        {
            _activeViewConfig = ListViewConfigs.Get(key);
            ApplyFilter();
        }
    }

    /// <summary>
    /// Re-reads every playlist's track set from the DB and rebuilds its ListViewConfig entry.
    /// Call this after operations that mutate playlist membership outside of direct playlist APIs.
    /// </summary>
    private void RefreshAllPlaylistConfigs()
    {
        var playlists = PlaylistStore.LoadAllPlaylists();
        foreach (var p in playlists)
        {
            var key = $"Playlist:{p.Id}";
            var trackIds = PlaylistStore.GetPlaylistTrackIds(p.Id);
            ListViewConfigs.Register(key, ListViewConfigs.BuildPlaylistConfig(p.Id, trackIds));
        }

        // If currently viewing a playlist, swap in the refreshed config so ApplyFilter uses it
        if (_activeViewConfig?.PlaylistId != null)
        {
            _activeViewConfig = ListViewConfigs.Get(_activeViewConfig.Key);
        }
    }

    /// <summary>Removes a whole selection from the active playlist with one rebuild + re-filter.</summary>
    internal void RemoveTracksFromPlaylist(IReadOnlyList<MediaItem> items)
    {
        if (items.Count == 0 || SelectedSidebarItem?.PlaylistId == null)
        {
            return;
        }

        var playlistId = SelectedSidebarItem.PlaylistId.Value;
        var scrollAnchor = GetScrollAnchor?.Invoke();

        foreach (var item in items)
        {
            PlaylistStore.RemoveTrackFromPlaylist(playlistId, item.Id);
        }

        ExportPlaylistFile(playlistId);

        var key = $"Playlist:{playlistId}";
        var trackIds = PlaylistStore.GetPlaylistTrackIds(playlistId);
        ListViewConfigs.Register(key, ListViewConfigs.BuildPlaylistConfig(playlistId, trackIds));
        _activeViewConfig = ListViewConfigs.Get(key);
        ApplyFilter();
        RestoreScrollAnchor?.Invoke(scrollAnchor);
    }

    /// <summary>
    /// Returns the active playlist ID if the current view is a playlist; null otherwise.
    /// Used by the view to enable drag-to-reorder.
    /// </summary>
    internal int? ActivePlaylistId => _activeViewConfig?.PlaylistId;

    /// <summary>
    /// Reorders a track within the currently-active playlist.
    /// fromIndex/toIndex are positions within the current FilteredItems list;
    /// <paramref name="insertBefore"/> places the moved track before (true) or after (false) the
    /// target - matching the insertion line the drag showed.
    /// </summary>
    internal void ReorderPlaylistTrack(int fromIndex, int toIndex, bool insertBefore = false)
    {
        if (_activeViewConfig?.PlaylistId == null)
        {
            return;
        }

        if (fromIndex < 0 || fromIndex >= FilteredItems.Count || toIndex < 0 || toIndex >= FilteredItems.Count || fromIndex == toIndex)
        {
            return;
        }

        var playlistId = _activeViewConfig.PlaylistId.Value;
        var scrollAnchor = GetScrollAnchor?.Invoke();

        // Move within current order then push the whole list back to DB.
        // Use the full DB order (not just filtered) so search-filtered reorders don't lose hidden tracks.
        var fullOrder = PlaylistStore.GetPlaylistTrackIds(playlistId);
        var movedItem = FilteredItems[fromIndex];
        var targetItem = FilteredItems[toIndex];

        var fromDbIdx = fullOrder.IndexOf(movedItem.Id);
        if (fromDbIdx < 0 || fullOrder.IndexOf(targetItem.Id) < 0)
        {
            return;
        }

        fullOrder.RemoveAt(fromDbIdx);
        int insertIdx = fullOrder.IndexOf(targetItem.Id);
        if (!insertBefore)
        {
            insertIdx++;
        }
        fullOrder.Insert(Math.Clamp(insertIdx, 0, fullOrder.Count), movedItem.Id);

        PlaylistStore.ReorderPlaylistTracks(playlistId, fullOrder);
        ExportPlaylistFile(playlistId);

        var key = $"Playlist:{playlistId}";
        ListViewConfigs.Register(key, ListViewConfigs.BuildPlaylistConfig(playlistId, fullOrder));
        _activeViewConfig = ListViewConfigs.Get(key);
        MoveWithinLiveView(movedItem, targetItem, insertBefore);
        RestoreScrollAnchor?.Invoke(scrollAnchor);
    }

    /// <summary>
    /// In-place ADD twin of <see cref="MoveWithinLiveView"/> for a single new row: appends to the
    /// live list and re-reads the same DataGridCollectionView when the active view shows the item,
    /// instead of the full ApplyFilter rebuild whose ItemsSource swap snaps the grid scroll. Always
    /// bumps the cache version so every other (and future) view rebuilds from _allItems on access.
    /// </summary>
    private void AddToLiveView(MediaItem item)
    {
        _dataVersion++;
        if (_activeViewConfig?.BaseFilter is { } visible && visible(item) && !FilteredItems.Contains(item))
        {
            var scrollAnchor = GetScrollAnchor?.Invoke();
            FilteredItems.Add(item);
            // The grid reads its own collection; changing it adds the row without redrawing the rest.
            LiveSource?.Add(item);
            UpdateViewStats(_activeViewConfig, FilteredItems);
            RestoreScrollAnchor?.Invoke(scrollAnchor);
            NotifyLiveViewCountChanged();
        }
    }

    /// <summary>
    /// The in-place live-view mutations above change FilteredItems' COUNT without reassigning the
    /// property, so count-derived bindings never hear about it - the "No music on this device yet"
    /// line sat over the first synced tracks until a view swap rebuilt the list.
    /// </summary>
    private void NotifyLiveViewCountChanged()
    {
        OnPropertyChanged(nameof(ShowEmptyView));
        OnPropertyChanged(nameof(ShowNoSearchResults));
    }

    /// <summary>In-place REMOVE twin of <see cref="MoveWithinLiveView"/> - same reasoning, same
    /// scroll preservation, same cache-version bump.</summary>
    private void RemoveFromLiveView(MediaItem item)
    {
        _dataVersion++;
        var scrollAnchor = GetScrollAnchor?.Invoke();
        if (FilteredItems.Remove(item))
        {
            LiveSource?.Remove(item);
            if (_activeViewConfig != null)
            {
                UpdateViewStats(_activeViewConfig, FilteredItems);
            }
            RestoreScrollAnchor?.Invoke(scrollAnchor);
            NotifyLiveViewCountChanged();
        }
    }

    /// <summary>
    /// Reflects a row move in the LIVE view: mutates the current FilteredItems list in place and
    /// re-reads the same DataGridCollectionView. Never goes through ApplyFilter for a reorder - that
    /// swaps the grid's ItemsSource (new list + new view), which resets its scroll position to the
    /// top for a frame before the restore lands: the visible "jump".
    /// </summary>
    private void MoveWithinLiveView(MediaItem moved, MediaItem? target, bool insertBefore)
    {
        var list = FilteredItems;
        int fromIdx = list.IndexOf(moved);
        if (fromIdx < 0)
        {
            return;
        }
        list.RemoveAt(fromIdx);
        int insertIdx = target != null ? list.IndexOf(target) : list.Count;
        if (insertIdx < 0)
        {
            insertIdx = list.Count;
        }
        else if (target != null && !insertBefore)
        {
            insertIdx++;
        }
        list.Insert(Math.Clamp(insertIdx, 0, list.Count), moved);

        // Same move on the collection the grid shows, so only that row moves.
        if (LiveSource is { } source)
        {
            int from = source.IndexOf(moved);
            int to = list.IndexOf(moved);
            if (from >= 0 && to >= 0 && to < source.Count && from != to)
            {
                source.Move(from, to);
            }
        }

        // The playlist's order changed, so its numbers did.
        StampOwnOrder(list);
    }

    /// <summary>
    /// Builds the playlist/Favorites header (name, source, stats, up to four mosaic covers)
    /// for the given view, or clears it for any other view. Covers are decoded off the UI
    /// thread; a fast re-selection is guarded so a stale build can't overwrite a newer view.
    /// </summary>
    private async Task BuildPlaylistHeaderAsync(SidebarItem? item)
    {
        List<MediaItem> tracks;
        string name;
        string source;

        if (item?.PlaylistId is int playlistId)
        {
            tracks = GetPlaylistMediaItems(playlistId);
            name = item.Name;
            source = await Task.Run(() => PlaylistStore.GetPlaylistSource(playlistId));
        }
        else if (item?.IsFavorites == true)
        {
            tracks = FavoriteMusicFiles();
            name = item.Name;
            source = "Favorites";
        }
        else
        {
            CurrentPlaylistHeader = null;
            return;
        }

        var count = tracks.Count;
        var totalDuration = TimeSpan.FromTicks(tracks.Sum(t => t.Duration?.Ticks ?? 0));
        var totalSize = tracks.Sum(t => t.FileSize ?? 0);

        // A year (or a span of them) says something about a playlist that its size doesn't.
        var years = FormatYearSpan(tracks);
        var parts = new List<string> { $"{count:N0} {(count == 1 ? "song" : "songs")}" };
        if (years.Length > 0)
        {
            parts.Add(years);
        }
        parts.Add(FormatPlaylistDuration(totalDuration));
        parts.Add(FormatHelper.FormatFileSize(totalSize));
        var summary = string.Join(" · ", parts);

        // A playlist whose songs all carry the same picture shows it full size; anything else shows
        // a tile per song - the first four tracks in playlist order, each with its own art or a
        // no-art placeholder (null). Duplicates in the grid are intentional: two songs with the
        // same cover give two identical tiles. Cells past the song count stay null, so a short
        // playlist pads with placeholders. Only the pictures decide this, never the tags.
        var (oneCover, covers) = await Task.Run(() =>
        {
            bool one = IsOneCover(tracks.Select(EmbeddedCoverHash));
            var first4 = one ? tracks.Take(1).ToList() : tracks.Take(4).ToList();
            var loaded = new List<Bitmap?>(4);
            foreach (var t in first4)
            {
                Bitmap? bmp = null;
                if (t.HasAlbumArt == true && !string.IsNullOrEmpty(t.FilePath))
                {
                    try
                    {
                        var bytes = ArtworkSource.EmbeddedArt(t.FilePath!);
                        if (bytes is { Length: > 0 })
                        {
                            bmp = ArtworkSource.BitmapFromBytes(bytes);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Debug(ex, "Playlist header cover load failed for {Path}", t.FilePath);
                    }
                }
                loaded.Add(bmp);   // null → the tile renders the no-art placeholder
            }
            return (one, loaded);
        });

        // The user may have switched views while covers decoded - don't clobber the new view.
        if (SelectedSidebarItem != item)
        {
            return;
        }

        CurrentPlaylistHeader = new PlaylistHeaderInfo
        {
            Name = name,
            SourceLabel = source,
            Summary = summary,
            IsOneCover = oneCover,
            Cover1 = covers.ElementAtOrDefault(0),
            Cover2 = covers.ElementAtOrDefault(1),
            Cover3 = covers.ElementAtOrDefault(2),
            Cover4 = covers.ElementAtOrDefault(3),
        };
    }

    /// <summary>
    /// True when there are at least two songs and every one carries the same embedded picture.
    /// Stops at the first song that differs or has none, so a mixed playlist costs one or two
    /// tag reads, not one per song.
    /// </summary>
    internal static bool IsOneCover(IEnumerable<string?> coverHashes)
    {
        string? first = null;
        int count = 0;
        foreach (var hash in coverHashes)
        {
            if (hash is null || (first is not null && hash != first))
            {
                return false;
            }
            first = hash;
            count++;
        }
        return count >= 2;
    }

    /// <summary>SHA-256 of a song's embedded cover, or null when it has none.</summary>
    private static string? EmbeddedCoverHash(MediaItem track)
    {
        if (track.HasAlbumArt != true || string.IsNullOrEmpty(track.FilePath))
        {
            return null;
        }
        var bytes = ArtworkSource.EmbeddedArt(track.FilePath);
        return bytes is { Length: > 0 } ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) : null;
    }

    /// <summary>
    /// The playlist's year, or the span it covers: "2001" when the songs agree, "1998-2004" when
    /// they don't, and empty when none of them say. Songs without a year are ignored rather than
    /// widening the span to zero.
    /// </summary>
    internal static string FormatYearSpan(IReadOnlyList<MediaItem> tracks)
    {
        var years = tracks.Select(t => t.Year).Where(y => y is > 0).Select(y => (int)y!.Value).ToList();
        if (years.Count == 0)
        {
            return string.Empty;
        }

        int first = years.Min(), last = years.Max();
        return first == last ? first.ToString() : $"{first}-{last}";
    }

    private static string FormatPlaylistDuration(TimeSpan d)
        => d.TotalHours >= 1
            ? $"{(int)d.TotalHours}:{d.Minutes:D2}:{d.Seconds:D2}"
            : $"{d.Minutes}:{d.Seconds:D2}";
}
