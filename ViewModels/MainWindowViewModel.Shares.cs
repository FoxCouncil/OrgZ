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

/// <summary>Libraries shared on the network: find, show, copy to the library, and remove from the sidebar.</summary>
internal partial class MainWindowViewModel
{
    /// <summary>Read-only OrgZ libraries discovered on the LAN, listed under DEVICES.</summary>
    internal ObservableCollection<SidebarItem> ShareItems { get; } = [];

    // Share key -> the tracks currently mounted from it, so a vanished share can be
    // withdrawn from the live list without disturbing anything else.
    private readonly Dictionary<string, List<MediaItem>> _shareTracks = new(StringComparer.OrdinalIgnoreCase);

    // When each mounted share's catalogue was last fetched - drives the periodic refresh.
    private readonly Dictionary<string, DateTime> _shareFetchedAt = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan ShareRefreshInterval = TimeSpan.FromMinutes(5);

    // Share-playlist view key -> the remote playlist it shows, for the Import verb.
    private readonly Dictionary<string, Services.Sharing.ShareDiscovery.SharePlaylist> _sharePlaylists = new(StringComparer.Ordinal);

    private bool _shareScanning;

    private Avalonia.Threading.DispatcherTimer? _shareScanTimer;

    /// <summary>
    /// Browses the LAN for OrgZ shares and reconciles the sidebar: newly-seen shares mount
    /// (catalogue fetched, tracks joined to the live list), vanished ones unmount cleanly.
    /// Best-effort and quiet - a LAN with no shares must cost nothing visible.
    /// </summary>
    internal async Task ScanForSharesAsync()
    {
        if (_shareScanning)
        {
            return;
        }

        _shareScanning = true;
        try
        {
            var found = await Services.Sharing.ShareDiscovery.BrowseAsync(TimeSpan.FromSeconds(2));

            // Never mount our own share back into our own sidebar. The advertiser
            // answers with a per-subnet address on a multi-homed host, so "our own"
            // means any of our interface addresses, not just the default-route one.
            var mine = Services.Sharing.MdnsAdvertiser.LocalInterfaceAddresses()
                .Select(i => i.Address.ToString())
                .ToHashSet(StringComparer.Ordinal);
            if (Services.Sharing.MdnsAdvertiser.LocalIPv4() is { } m)
            {
                mine.Add(m);
            }
            found.RemoveAll(s => s.Address is { } a && mine.Contains(a));

            var live = found.Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var goneKey in _shareTracks.Keys.Where(k => !live.Contains(k)).ToList())
            {
                UnmountShare(goneKey);
            }

            foreach (var share in found.Where(s => !_shareTracks.ContainsKey(s.Key)))
            {
                var tracks = await Services.Sharing.ShareDiscovery.FetchCatalogueAsync(share);
                if (tracks.Count == 0)
                {
                    continue;
                }

                var playlists = await Services.Sharing.ShareDiscovery.FetchPlaylistsAsync(share);
                MountShare(share, tracks, playlists);
            }

            // Refresh stale catalogues on already-mounted shares: new tracks on the peer
            // used to appear only after it vanished from mDNS and came back. Remount only
            // when the content actually changed, so the sidebar doesn't churn every pass.
            foreach (var share in found.Where(s => _shareTracks.ContainsKey(s.Key)))
            {
                if (_shareFetchedAt.TryGetValue(share.Key, out var fetchedAt)
                    && DateTime.UtcNow - fetchedAt < ShareRefreshInterval)
                {
                    continue;
                }

                var tracks = await Services.Sharing.ShareDiscovery.FetchCatalogueAsync(share);
                _shareFetchedAt[share.Key] = DateTime.UtcNow;
                if (tracks.Count == 0)
                {
                    continue;   // transient fetch failure - keep the catalogue we have
                }

                var current = _shareTracks[share.Key];
                var unchanged = current.Count == tracks.Count
                    && current.Select(t => t.Id).ToHashSet(StringComparer.Ordinal)
                        .SetEquals(tracks.Select(t => t.Id));
                if (unchanged)
                {
                    continue;
                }

                var playlists = await Services.Sharing.ShareDiscovery.FetchPlaylistsAsync(share);
                UnmountShare(share.Key);
                MountShare(share, tracks, playlists);
                _log.Information("Refreshed share {Key}: now {Count} track(s)", share.Key, tracks.Count);
            }
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "share scan failed");
        }
        finally
        {
            _shareScanning = false;
        }
    }

    /// <summary>
    /// Mounts a share from supplied data instead of the network. Docs screenshot harness only -
    /// a real share arrives through mDNS discovery.
    /// </summary>
    internal void MountShareForScreenshots(
        Services.Sharing.DiscoveredShare share,
        List<MediaItem> tracks,
        List<Services.Sharing.ShareDiscovery.SharePlaylist> playlists)
        => MountShare(share, tracks, playlists);

    private void MountShare(Services.Sharing.DiscoveredShare share, List<MediaItem> tracks, List<Services.Sharing.ShareDiscovery.SharePlaylist> playlists)
    {
        var viewKey = $"Share:{share.Key}";
        ListViewConfigs.Register(viewKey, ListViewConfigs.BuildShareConfig(share.Key));

        _shareTracks[share.Key] = tracks;
        _shareFetchedAt[share.Key] = DateTime.UtcNow;
        _allItems.AddRange(tracks);

        var node = new SidebarItem
        {
            Name = share.Name,
            Icon = "fa-solid fa-network-wired",
            Category = "SHARES",
            IsEnabled = true,
            ViewConfigKey = viewKey,
        };

        // The remote's playlists hang under the share the way a device's do - in the same
        // folders their owner keeps them in. Each is an ordered-ids view over the mounted
        // tracks; Import (sidebar context menu) copies it - files and all - into the local
        // library, folder included.
        var folderNodes = new Dictionary<string, SidebarItem>(StringComparer.OrdinalIgnoreCase);

        SidebarItem FolderNode(string path)
        {
            if (folderNodes.TryGetValue(path, out var existing))
            {
                return existing;
            }
            var slash = path.LastIndexOf('/');
            var folder = new SidebarItem
            {
                Name = slash < 0 ? path : path[(slash + 1)..],
                Icon = "fa-solid fa-folder",
                Category = "SHARES",
                IsEnabled = true,
                IsPlaylistFolder = true,
                FolderPath = path,
                ViewConfigKey = $"ShareFolder:{share.Key}:{path}",
            };
            folderNodes[path] = folder;
            (slash < 0 ? node : FolderNode(path[..slash])).Children.Add(folder);
            return folder;
        }

        // Folders first at each level, then playlists - the order the local tree uses.
        foreach (var path in playlists.Select(p => p.Folder).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            FolderNode(path);
        }

        for (var i = 0; i < playlists.Count; i++)
        {
            var playlistKey = $"SharePlaylist:{share.Key}:{i}";
            ListViewConfigs.Register(playlistKey, ListViewConfigs.BuildSharePlaylistConfig(playlistKey, playlists[i].TrackIds));
            _sharePlaylists[playlistKey] = playlists[i];

            var row = new SidebarItem
            {
                Name = playlists[i].Name,
                // The remote's Favorites wears the same star it wears at home, keyed
                // off the wire's playlist TYPE - a remote's ordinary playlist that
                // happens to be called "Favorites" stays a plain list.
                Icon = playlists[i].IsFavorites ? "fa-solid fa-star" : "fa-solid fa-list-ul",
                Category = "SHARES",
                IsEnabled = true,
                ViewConfigKey = playlistKey,
                FolderPath = playlists[i].Folder,
            };
            (playlists[i].Folder.Length == 0 ? node : FolderNode(playlists[i].Folder)).Children.Add(row);
        }

        ShareItems.Add(node);

        _log.Information("Mounted share \"{Name}\" ({Key}) with {Count} track(s), {Playlists} playlist(s)", share.Name, share.Key, tracks.Count, playlists.Count);
        ApplyFilter();
    }

    /// <summary>
    /// Copies share tracks into the local library: each is downloaded over its stream
    /// URL into the music folder and imported through the normal scan pipeline, so tags,
    /// analysis and the database row all come out exactly as a local file's would.
    /// Returns share-id → imported local id for the tracks that made it (a track whose
    /// filename already exists locally is skipped and simply not in the map).
    /// </summary>
    internal async Task<Dictionary<string, string>> ImportShareTracksToLibraryAsync(IReadOnlyList<MediaItem> shareTracks)
    {
        var imported = new Dictionary<string, string>(StringComparer.Ordinal);
        var failures = 0;

        foreach (var track in shareTracks.Where(Services.Sharing.ShareDiscovery.IsShareItem))
        {
            try
            {
                // Inside the try: a hostile catalogue whose path is rejected fails this one
                // track (logged and counted) instead of ending the whole import.
                var destPath = LibraryDestinationFor(track);

                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                if (!File.Exists(destPath) && !await Services.Sharing.ShareDiscovery.DownloadTrackAsync(track, destPath))
                {
                    failures++;
                    continue;
                }

                var newItem = FileScanner.CreateMediaItemFromPath(destPath);
                if (newItem is null)
                {
                    failures++;
                    continue;
                }

                // Analysis (TagLib) + the DB write go to the pool: this loop runs per
                // imported track between awaits, so inline they stuttered the window
                // for the whole import.
                await Task.Run(() =>
                {
                    AudioFileAnalyzer.AnalyzeFile(newItem);
                    MediaCache.UpsertMusic(newItem);
                });

                if (_allItems.All(i => i.Id != newItem.Id))
                {
                    _allItems.Add(newItem);
                }

                imported[track.Id] = newItem.Id;
            }
            catch (Exception ex)
            {
                failures++;
                _log.Warning(ex, "Share import failed for {Title}", track.Title);
            }
        }

        _log.Information("Imported {Count} share track(s) into the library ({Failures} failed)", imported.Count, failures);
        ApplyFilter();
        return imported;
    }

    /// <summary>
    /// Imports a remote playlist: copies its tracks into the library (skipping any that
    /// already came over), then recreates the playlist locally with the same name and
    /// order. The sidebar picks the new playlist up immediately.
    /// </summary>
    internal async Task ImportSharePlaylistAsync(SidebarItem playlistNode)
    {
        if (playlistNode.ViewConfigKey is not { } key || !_sharePlaylists.TryGetValue(key, out var playlist))
        {
            return;
        }

        // The playlist's ids are namespaced share ids - resolve them to the mounted
        // MediaItems, preserving the remote order.
        var byId = _allItems.Where(Services.Sharing.ShareDiscovery.IsShareItem).ToDictionary(i => i.Id, StringComparer.Ordinal);
        var tracks = playlist.TrackIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        if (tracks.Count == 0)
        {
            return;
        }

        var imported = await ImportShareTracksToLibraryAsync(tracks);

        var playlistId = PlaylistStore.CreatePlaylist(playlist.Name, "Share", folder: playlist.Folder, year: playlist.Year);
        foreach (var shareId in playlist.TrackIds)
        {
            if (imported.TryGetValue(shareId, out var localId))
            {
                PlaylistStore.AddTrackToPlaylist(playlistId, localId);
            }
        }

        LoadPlaylistSidebarItems();
        PlaylistsChanged?.Invoke();
        _log.Information("Imported share playlist \"{Name}\" with {Count} track(s)", playlist.Name, imported.Count);
    }

    private void UnmountShare(string shareKey)
    {
        if (_shareTracks.Remove(shareKey, out var tracks))
        {
            foreach (var track in tracks)
            {
                _allItems.Remove(track);
            }
        }

        var playlistPrefix = $"SharePlaylist:{shareKey}:";
        foreach (var stale in _sharePlaylists.Keys.Where(k => k.StartsWith(playlistPrefix, StringComparison.Ordinal)).ToList())
        {
            _sharePlaylists.Remove(stale);
        }

        Services.Sharing.ShareStreamRelay.Unregister(shareKey);

        var viewKey = $"Share:{shareKey}";
        if (ShareItems.FirstOrDefault(i => i.ViewConfigKey == viewKey) is { } item)
        {
            ShareItems.Remove(item);
        }

        // Viewing the share (or one of its playlists) that just vanished? Fall back to
        // the library rather than leaving a dead view selected.
        if (LibraryItems.Count > 0
            && SelectedSidebarItem?.ViewConfigKey is { } selectedKey
            && (selectedKey == viewKey || selectedKey.StartsWith(playlistPrefix, StringComparison.Ordinal)))
        {
            SelectedSidebarItem = LibraryItems[0];
        }

        _log.Information("Unmounted share {Key}", shareKey);
        ApplyFilter();
    }
}
