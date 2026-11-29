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

/// <summary>Tracks on a device: what it accepts, add, remove, rename, reorder, and the copy back to the library.</summary>
internal partial class MainWindowViewModel
{
    /// <summary>
    /// Snapshot of currently connected devices - safe to enumerate from the view layer
    /// without holding a reference to the live _connectedDevices dictionary.
    /// </summary>
    internal IReadOnlyList<ConnectedDevice> ConnectedDevicesSnapshot()
        => _connectedDevices.Values.ToList();

    /// <summary>
    /// Resolves the connected device a "Device:{mount}" sidebar node points at.
    /// </summary>
    internal ConnectedDevice? DeviceForSidebarItem(SidebarItem? item)
    {
        var mount = ResolveDeviceMountPath(item?.ViewConfigKey, _connectedDevices.Keys);
        return mount is not null && _connectedDevices.TryGetValue(mount, out var dev) ? dev : null;
    }

    /// <summary>
    /// Resolves a sidebar <c>ViewConfigKey</c> to the mount path of the device it belongs to, or null
    /// when it isn't a device view. The device's Podcasts/Audiobooks child views suffix the mount path
    /// with the media kind (<c>"Device:E:\:Podcast"</c>), so a bare exact lookup misses - this matches
    /// against the known mount paths (longest prefix wins) instead. Pulled out and made pure so the
    /// resolution is unit-tested: a miss here silently kills "Remove from iPod" and podcast sync from
    /// those sub-views (dev resolves null → the CRUD call no-ops), which is exactly how it regressed.
    /// </summary>
    internal static string? ResolveDeviceMountPath(string? viewConfigKey, IEnumerable<string> knownMountPaths)
    {
        if (viewConfigKey is not { } key || !key.StartsWith("Device:", StringComparison.Ordinal))
        {
            return null;
        }
        var rest = key["Device:".Length..];
        string? best = null;
        foreach (var mount in knownMountPaths)
        {
            if (string.Equals(rest, mount, StringComparison.OrdinalIgnoreCase))
            {
                return mount;   // the device's own root node ("Device:{mount}")
            }
            if (rest.StartsWith(mount, StringComparison.OrdinalIgnoreCase) && (best is null || mount.Length > best.Length))
            {
                best = mount;   // a "{mount}:Podcast" / ":Audiobook" child view - longest match wins
            }
        }
        return best;
    }

    /// <summary>
    /// Whether a view/cache key belongs to the device at <paramref name="mountPath"/> - its root view
    /// ("Device:{mount}") or any sub-view ("Device:{mount}:Podcast", ":Audiobook", ":Playlist:{id}").
    /// Boundary-aware on purpose: unlike a bare prefix match, "Device:/media/ipod" does NOT claim
    /// "Device:/media/ipod-red"'s keys, so tearing one device down can't take a sibling's views with it.
    /// Drives the disconnect teardown (view-cache eviction + selection fallback).
    /// </summary>
    internal static bool IsDeviceViewKeyFor(string? viewConfigKey, string mountPath)
    {
        if (viewConfigKey is null)
        {
            return false;
        }
        var root = $"Device:{mountPath}";
        return string.Equals(viewConfigKey, root, StringComparison.OrdinalIgnoreCase)
            || viewConfigKey.StartsWith($"{root}:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether dragging <paramref name="item"/> onto the given device node is allowed: a Music
    /// item on any writable stock iPod, or an Audiobook when the tier carries audiobooks NATIVELY
    /// (media_type/media_kind 8) - a device without the concept refuses rather than mislabeling a
    /// book as a song. Other media kinds / device types reject so the drop cursor shows "no".
    /// </summary>
    internal bool CanAcceptMediaDrop(SidebarItem? deviceItem, MediaItem? item)
    {
        if (item is null || item.Kind is not (MediaKind.Music or MediaKind.Audiobook))
        {
            return false;
        }
        var dev = DeviceForSidebarItem(deviceItem);
        if (dev is not { DeviceType: DeviceType.StockIPod } || !IPodCapabilities.SupportsDatabaseWrite(dev.IpodGeneration))
        {
            return false;
        }
        return item.Kind != MediaKind.Audiobook || IPodDevice.For(dev).SupportsAudiobooks;
    }

    /// <summary>
    /// Whether the media right-click > Sync submenu should offer <paramref name="device"/> for
    /// <paramref name="item"/>: a local music/audiobook file (not one already on a device) whose
    /// tier can write it - any playlist-capable tier for music, an audiobook-capable tier for books.
    /// </summary>
    internal bool CanSyncItemToDevice(MediaItem item, ConnectedDevice device)
    {
        if (item.Kind is not (MediaKind.Music or MediaKind.Audiobook)
            || string.IsNullOrEmpty(item.FilePath)
            || item.Source?.StartsWith("device:", StringComparison.Ordinal) == true)
        {
            return false;
        }
        var ipod = IPodDevice.For(device);
        return item.Kind == MediaKind.Audiobook ? ipod.SupportsAudiobooks : ipod.SupportsTrackAdd;
    }

    internal bool IsItemAlreadyOnDevice(MediaItem item, ConnectedDevice device)
        => DeviceMatcherFor(device).Contains(item);

    // Per-device "already here" matchers. Building the Sync submenu asks this once per device per
    // SELECTED ROW, and the old scan walked all of _allItems for each of those questions - so
    // opening a context menu over a big library with a device attached was O(rows x devices)
    // string work. Keyed by mount + the library's version counter, so a stale one can't outlive
    // an edit.
    private readonly Dictionary<string, (int Version, DeviceTrackIdentity.DeviceMatcher Matcher)> _deviceMatchers = new(StringComparer.Ordinal);

    private DeviceTrackIdentity.DeviceMatcher DeviceMatcherFor(ConnectedDevice device)
    {
        var source = $"device:{device.MountPath}";
        if (_deviceMatchers.TryGetValue(source, out var cached) && cached.Version == _dataVersion)
        {
            return cached.Matcher;
        }

        var matcher = new DeviceTrackIdentity.DeviceMatcher(_allItems.Where(i => i.Source == source));
        _deviceMatchers[source] = (_dataVersion, matcher);
        return matcher;
    }

    /// <summary>
    /// Media right-click > Sync > (device): imports one track onto the device through its tier
    /// backend (media_type auto-detected for audiobooks). Skips a track already there by
    /// artist+title, and never creates a playlist - the single item just joins the device library.
    /// </summary>
    internal async Task SyncItemToDeviceAsync(MediaItem item, ConnectedDevice device)
    {
        if (!CanSyncItemToDevice(item, device) || !File.Exists(item.FilePath!))
        {
            return;
        }

        var ffmpeg = ResolveFfmpeg();
        if (device.DeviceType == DeviceType.StockIPod && ffmpeg is null)
        {
            UpdateMainStatus("ffmpeg wasn't found — needed to transcode for the iPod.");
            return;
        }

        var deviceSource = $"device:{device.MountPath}";
        if (DeviceMatcherFor(device).Contains(item))
        {
            UpdateMainStatus($"“{item.Title}” is already on {device.Name}.");
            return;
        }

        var ipod = IPodDevice.For(device);
        var (ct, owns) = BeginSyncScope(device);
        BeginLcdBusy($"Syncing to {device.Name}");
        try
        {
            // Block-scoped using (not `using var`): opening the batch and the commit its Dispose
            // performs both belong to this try, so a mount that dies mid-copy is reported here
            // instead of unwinding out of the async void drop handler and killing the process.
            using (var batch = ipod.BeginBatchWrite())
            {
                var deviceItem = await AddTrackToDeviceCoreAsync(ipod, item, ffmpeg ?? "ffmpeg", ct);
            }

            IPodArtworkReader.Invalidate(device.MountPath);
            device.SetSpaceFrom(_allItems.Where(i => i.Source == deviceSource));
            _log.Information("Synced “{Title}” to {Device}", item.Title, device.MountPath);
            UpdateMainStatus($"Synced “{item.Title}” to {device.Name}.");
        }
        catch (OperationCanceledException)
        {
            if (!owns)
            {
                throw;   // the outer gesture owns the cancelled-messaging
            }
            UpdateMainStatus($"Sync to {device.Name} cancelled.");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to sync {Track} to {Device}", item.FilePath, device.MountPath);
            UpdateMainStatus($"Couldn't sync “{item.Title}” to {device.Name} — {ex.Message}");
        }
        finally
        {
            EndSyncScope(device, owns);
            EndLcdBusy();
        }
    }

    /// <summary>
    /// Row menu > Sync > (device) for the whole selection. One track takes the single-track
    /// path above; several go through the same multi-track sync a playlist uses (one batch
    /// write, host-side work ahead of the copy, one summary), with no playlist written.
    /// Selected rows the device cannot take (a stream, a track already on a device) are left out.
    /// </summary>
    internal async Task SyncItemsToDeviceAsync(IReadOnlyList<MediaItem> items, ConnectedDevice device)
    {
        var tracks = items.Where(i => CanSyncItemToDevice(i, device)).ToList();
        if (tracks.Count == 0)
        {
            return;
        }
        if (tracks.Count == 1)
        {
            await SyncItemToDeviceAsync(tracks[0], device);
            return;
        }

        await SyncPlaylistToDeviceAsync(null, tracks, device, isSelection: true);
    }

    /// <summary>
    /// THE one way a track's bytes land on a device - drag-drop, right-click Sync, playlist sync,
    /// full device sync, and audiobook sync all funnel here so the gestures can never diverge again.
    /// The LCD detail row shows the live phase + track title ("Transcoding “X”…" / "Copying “X”…")
    /// with that phase's true 0..1 bar; batch callers pass index/count for a "(i/N) " prefix - the
    /// only textual difference between a single add and a batch. Cancellation-aware end to end: the
    /// LCD Cancel X trips the token, the tier aborts mid-transcode/mid-copy and deletes its torn
    /// output, and nothing joins the live view.
    /// </summary>
    private async Task<MediaItem> AddTrackToDeviceCoreAsync(IPodDevice ipod, MediaItem track, string ffmpeg, CancellationToken ct, int index = 0, int count = 1, string? preparedFile = null)
    {
        var prefix = count > 1 ? $"({index}/{count}) " : string.Empty;
        var title = track.Title ?? track.FileName ?? "track";

        // Analyze-at-sync: a track crossing to a device gets its loudness measured if it never was.
        // The LIBRARY file is tagged (permanent - the library analyzes itself through use), and the
        // tier picks the value up for the transcoded copy's tag + the device row's soundcheck field.
        if (track.ReplayGainTrackGainDb is null && !string.IsNullOrEmpty(track.FilePath) && File.Exists(track.FilePath)
            && track.Source?.StartsWith("device:", StringComparison.Ordinal) != true)
        {
            SetLcdBusy($"{prefix}Analyzing “{title}”…", 0);
            ct.ThrowIfCancellationRequested();
            var gain = await ReplayGainService.ComputeAndTagAsync(track.FilePath, ffmpeg, ct);
            if (gain is { } g)
            {
                track.ReplayGainTrackGainDb = g;
                FireAndForget(Task.Run(() => MediaCache.UpdateReplayGain(track.Id, g), CancellationToken.None), "replay-gain persist");
            }
        }

        SetLcdBusy(prefix + (ipod.WillTranscode(track) ? $"Transcoding “{title}”…" : $"Copying “{title}”…"), 0);
        var deviceItem = await ipod.AddTrackAsync(track, ffmpeg,
            (stage, f) => SetLcdBusy(prefix + (stage == "transcode" ? $"Transcoding “{title}”…" : $"Copying “{title}”…"), f), ct, preparedFile);
        _allItems.Add(deviceItem);
        AddToLiveView(deviceItem);

        // Nudge the capacity bar per landed track - a long sync otherwise reads "Audio 0 B"
        // until the end-of-sync SetSpaceFrom, which stays the authority.
        ipod.Device.AdjustSpaceFor(deviceItem, deviceItem.FileSize ?? 0);
        return deviceItem;
    }

    /// <summary>
    /// Cancellation scope for a sync gesture. The OUTERMOST caller creates the token (owns = true)
    /// and clears it in <see cref="EndSyncScope"/>; nested syncs (a full device sync running its
    /// playlists) reuse it - so one press of the LCD Cancel X stops the whole gesture, not just the
    /// sub-sync that happened to be running.
    /// </summary>
    private (CancellationToken Token, bool Owns) BeginSyncScope(ConnectedDevice device) => _deviceSyncScopes.Begin(device.MountPath);

    private void EndSyncScope(ConnectedDevice device, bool owns) => _deviceSyncScopes.End(device.MountPath, owns);

    /// <summary>Right-click "Remove from iPod": deletes the item - any media kind - from the connected
    /// device via the per-tier backend (Nano 5G SQLite, binary iTunesDB, or Rockbox filesystem): its
    /// database rows and its audio file, then drops it from the live list. Reports loudly when a tier
    /// has no remove backend.</summary>
    /// <summary>Removes a whole selection from the device, sequentially - each track keeps
    /// the singular path's space accounting and per-track error reporting.</summary>
    internal async Task RemoveFromDeviceAsync(IReadOnlyList<MediaItem> tracks)
    {
        foreach (var track in tracks)
        {
            await RemoveFromDeviceAsync(track);
        }
    }

    internal async Task RemoveFromDeviceAsync(MediaItem? track)
    {
        if (track is null)
        {
            return;
        }
        var dev = DeviceForSidebarItem(SelectedSidebarItem);
        if (dev is null)
        {
            return;
        }

        try
        {
            await IPodDevice.For(dev).RemoveTrackAsync(track);

            _allItems.Remove(track);
            if (track.FileSize is { } removedSize && removedSize > 0)
            {
                dev.AdjustSpaceFor(track, -removedSize);
            }
            IPodArtworkReader.Invalidate(dev.MountPath);
            RemoveFromLiveView(track);
            UpdateMainStatus($"Removed “{track.Title}” from {dev.Name}.");
        }
        catch (NotImplementedException)
        {
            UpdateMainStatus($"Removing isn't supported on {dev.Name}.");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to remove {Track} from {Device}", track.FilePath, dev.MountPath);
            UpdateMainStatus($"Couldn't remove “{track.Title}”: {ex.Message}");
        }
    }

    /// <summary>
    /// Right-click "Rename…" on a device: writes the new name the iTunes way - DeviceInfo file on a
    /// stock iPod (the authoritative, unclipped name) plus the volume label as a mirror (FAT32 clips
    /// it at 11 chars) - then re-fingerprints so the sidebar and info bar pick it up live.
    /// </summary>
    internal async Task RenameDeviceAsync(SidebarItem? item)
    {
        var dev = DeviceForSidebarItem(item);
        if (dev is null || item is null)
        {
            return;
        }

        var dialog = new Views.PlaylistNameDialog(dev.Name, title: "Rename Device", prompt: "Device name:");
        var result = await dialog.ShowDialog<string?>(_window);
        if (string.IsNullOrWhiteSpace(result) || result.Trim() == dev.Name)
        {
            return;
        }
        var name = result.Trim();

        try
        {
            // A rename writes the device database: it takes its turn with a sync that is running.
            await DeviceWriteGate.RunAsync(dev.MountPath, () =>
            {
                if (dev.DeviceType == DeviceType.StockIPod)
                {
                    IPodRename.WriteName(dev.MountPath, name);

                    // iTunes shows the iTunesDB master playlist's name as the DEVICE name (that's
                    // why a renamed iPod kept its old identity there) - rename it in step.
                    IPodTrackImporter.RenameMasterPlaylist(dev.MountPath, dev.IpodGeneration, dev.FireWireGuid, name);
                }
                IPodRename.TrySetVolumeLabel(dev.MountPath, name);
                return Task.CompletedTask;
            });
            _log.Information("Renamed device {Mount} to {Name}", dev.MountPath, name);
            UpdateMainStatus($"Renamed to “{name}”.");
            RefreshDeviceInfo(item);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Rename failed for {Mount}", dev.MountPath);
            UpdateMainStatus($"Couldn't rename {dev.Name} — {ex.Message}");
        }
    }

    /// <summary>
    /// Drag-onto-device import: delegates to <see cref="SyncItemToDeviceAsync"/> so a drop and the
    /// right-click "Sync > (device)" are one code path - same duplicate check, same batch write,
    /// same space accounting, same progress surface. They diverged once (drag skipped the duplicate
    /// check and demanded ffmpeg even for Rockbox); never again.
    /// </summary>
    internal async Task ImportMediaToDeviceAsync(SidebarItem? deviceItem, MediaItem? track)
    {
        if (!CanAcceptMediaDrop(deviceItem, track) || track is null)
        {
            return;
        }
        await SyncItemToDeviceAsync(track, DeviceForSidebarItem(deviceItem)!);
    }



    /// <summary>Locates ffmpeg on PATH, then a bundled copy next to the app.</summary>
    private static string? ResolveFfmpeg() => ExecutableResolver.Find("ffmpeg");

    /// <summary>
    /// Sends a specific playlist (or Favorites) to a connected device from the sidebar's "send to device"
    /// entry. Resolves the tracks, then hands off to the tier-agnostic <see cref="SyncPlaylistToDeviceAsync"/>
    /// (copy/transcode + native playlist) - one path for stock iPods and Rockbox alike.
    /// </summary>
    internal async Task SendPlaylistToDevice(SidebarItem playlistItem, ConnectedDevice device)
    {
        List<MediaItem> tracks;
        if (playlistItem.PlaylistId is int pid)
        {
            var lookup = BuildItemLookup();
            tracks = await Task.Run(() => GetPlaylistMediaItems(pid, lookup));
        }
        else if (playlistItem.IsFavorites)
        {
            tracks = FavoriteMusicFiles();
        }
        else
        {
            return;
        }

        var name = string.IsNullOrWhiteSpace(playlistItem.Name) ? "Playlist" : playlistItem.Name;
        await SyncPlaylistToDeviceAsync(name, tracks, device);
    }

    internal static string NormalizeMatchKey(string? artist, string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }
        return $"{(artist ?? "").Trim()}|{title.Trim()}";
    }

    internal static string ToDeviceRelativePath(string absoluteDevicePath, string mountPath)
    {
        // Strip the mount prefix so the M3U uses Rockbox-style absolute-to-device paths
        // ("/Music/Rush/Signals/01.mp3") rather than host-specific ones ("/run/media/...").
        if (absoluteDevicePath.StartsWith(mountPath, StringComparison.OrdinalIgnoreCase))
        {
            var rel = absoluteDevicePath[mountPath.Length..].Replace('\\', '/');
            return rel.StartsWith('/') ? rel : '/' + rel;
        }
        return absoluteDevicePath.Replace('\\', '/');
    }

    internal static string ToMountAbsolute(string deviceRelativePath, string mountPath)
    {
        var rel = deviceRelativePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        return Path.GetFullPath(Path.Combine(mountPath, rel));
    }

    /// <summary>
    /// The connected device whose flat play order the current view shows, when that device's tier
    /// supports reordering (Shuffles - the iTunesSD list IS the play order). Null for every other view,
    /// including a device's kind sub-views. Used by the view to enable drag-to-reorder.
    /// </summary>
    internal ConnectedDevice? ActiveReorderableDevice
    {
        get
        {
            var key = _activeViewConfig?.Key;
            if (key == null)
            {
                return null;
            }
            var dev = _connectedDevices.Values.FirstOrDefault(d => string.Equals(key, $"Device:{d.MountPath}", StringComparison.OrdinalIgnoreCase));
            if (dev == null || dev.DeviceType != DeviceType.StockIPod)
            {
                return null;
            }
            return IPodDevice.For(dev).SupportsReorder ? dev : null;
        }
    }

    /// <summary>The newest play order per device that is not written yet.</summary>
    private readonly Helpers.LatestOnlyQueue<IReadOnlyList<MediaItem>> _pendingDeviceOrders = new();

    /// <summary>
    /// Moves one track within the device's flat play order and persists the new order to the device.
    /// Item-based on purpose: the device view shows _allItems insertion order (the scan order = the
    /// on-device order; it has no Sorter), so moving the item within _allItems IS the reorder. A null
    /// <paramref name="target"/> moves the track to the end of the device's order;
    /// <paramref name="insertBefore"/> places it before (true) or after (false) the target - matching
    /// the insertion line the drag showed.
    /// </summary>
    internal void ReorderDeviceTrack(MediaItem? moved, MediaItem? target, bool insertBefore = false)
    {
        var dev = ActiveReorderableDevice;
        if (dev == null || moved == null || ReferenceEquals(moved, target))
        {
            return;
        }

        var source = $"device:{dev.MountPath}";
        int fromAll = _allItems.IndexOf(moved);
        int toAll = target != null ? _allItems.IndexOf(target) : -1;
        if (fromAll < 0 || moved.Source != source || (target != null && toAll < 0))
        {
            return;
        }

        var scrollAnchor = GetScrollAnchor?.Invoke();
        _allItems.RemoveAt(fromAll);
        if (target == null)
        {
            int last = -1;
            for (int i = 0; i < _allItems.Count; i++)
            {
                if (_allItems[i].Source == source && _allItems[i].Kind == MediaKind.Music)
                {
                    last = i;
                }
            }
            _allItems.Insert(last + 1, moved);
        }
        else
        {
            int insertIdx = _allItems.IndexOf(target);
            if (!insertBefore)
            {
                insertIdx++;
            }
            _allItems.Insert(Math.Clamp(insertIdx, 0, _allItems.Count), moved);
        }
        MoveWithinLiveView(moved, target, insertBefore);
        RestoreScrollAnchor?.Invoke(scrollAnchor);

        var ordered = _allItems.Where(i => i.Source == source && i.Kind == MediaKind.Music).ToList();

        // Each drag used to start its own write of the device's order, at once. Now the newest
        // order waits here: a write that is already waiting for the device takes it, so a burst
        // of drags (or drags made during a sync) becomes one write of the last order.
        if (!_pendingDeviceOrders.Offer(dev.MountPath, ordered))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await DeviceWriteGate.RunAsync(dev.MountPath, async () =>
                {
                    // Taken inside the gate, so every drag made while this waited is in it.
                    if (_pendingDeviceOrders.TryTake(dev.MountPath, out var latest))
                    {
                        await IPodDevice.For(dev).ReorderAsync(latest);
                        _log.Information("Reordered play order on {Device}: {Count} tracks", dev.MountPath, latest.Count);
                    }
                });
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Failed to reorder tracks on {Device}", dev.MountPath);
                UI(() => UpdateMainStatus($"Couldn't reorder on {dev.Name}: {ex.Message}"));
            }
        });
    }

    /// <summary>
    /// Reverse sync: copies a track OFF a connected device into the local library folder
    /// ({library}/{Artist}/{Album}/), imports it, and optionally favorites it or adds it to a
    /// playlist. FairPlay-protected files are refused (they only play on the buyer's authorized
    /// devices); soft duplicates (same title + artist already in the library), low-quality sources
    /// (&lt; 128 kbps), and extension/format mismatches warn before anything is copied.
    /// </summary>
    internal Task SyncDeviceTrackToLibraryAsync(MediaItem deviceItem, bool addToFavorites, int? playlistId)
        => SyncDeviceTrackToLibraryAsync(deviceItem, addToFavorites, playlistId, nameTheTrack: false);

    /// <summary>
    /// Row menu > Sync to Library for the whole selection: each selected device track in turn.
    /// A track with a warning asks on its own, and with several tracks the question names the
    /// track; a "no" leaves that one track out and the rest go on.
    /// </summary>
    internal async Task SyncDeviceTracksToLibraryAsync(IReadOnlyList<MediaItem> deviceItems, bool addToFavorites, int? playlistId)
    {
        int done = 0;
        foreach (var deviceItem in deviceItems)
        {
            if (await SyncDeviceTrackToLibraryAsync(deviceItem, addToFavorites, playlistId, nameTheTrack: deviceItems.Count > 1))
            {
                done++;
            }
        }

        if (deviceItems.Count > 1)
        {
            UpdateMainStatus($"Synced {done} of {deviceItems.Count} tracks to {(addToFavorites ? "Favorites" : playlistId != null ? "the playlist" : "your library")}.");
        }
    }

    /// <summary>True when the track was copied and imported.</summary>
    private async Task<bool> SyncDeviceTrackToLibraryAsync(MediaItem deviceItem, bool addToFavorites, int? playlistId, bool nameTheTrack)
    {
        if (deviceItem.Source?.StartsWith("device:", StringComparison.Ordinal) != true || string.IsNullOrEmpty(deviceItem.FilePath) || !File.Exists(deviceItem.FilePath))
        {
            UpdateMainStatus($"Can't sync “{deviceItem.Title}” — the file isn't reachable on the device.");
            return false;
        }
        if (string.IsNullOrEmpty(App.FolderPath))
        {
            UpdateMainStatus("No library folder is configured.");
            return false;
        }
        if (IsProtectedTrack(deviceItem.FilePath))
        {
            UpdateMainStatus($"“{deviceItem.Title}” is FairPlay-protected — it can't be synced to the library.");
            return false;
        }

        var warnings = new List<string>();
        var dup = _allItems.FirstOrDefault(i => IsLocalLibraryFile(i) && i.Kind == MediaKind.Music
            && !string.IsNullOrWhiteSpace(i.Title) && string.Equals(i.Title, deviceItem.Title, StringComparison.OrdinalIgnoreCase)
            && string.Equals(i.Artist ?? string.Empty, deviceItem.Artist ?? string.Empty, StringComparison.OrdinalIgnoreCase));
        if (dup != null)
        {
            warnings.Add($"Your library already has “{dup.Title}” by {(string.IsNullOrWhiteSpace(dup.Artist) ? "an unknown artist" : dup.Artist)}.");
        }
        if (deviceItem.AudioBitrate is > 0 and < 128)
        {
            warnings.Add($"This file is low quality ({deviceItem.AudioBitrate} kbps).");
        }
        if (deviceItem.FileNameMatchesHeaders == false)
        {
            warnings.Add("Its file extension doesn't match its actual audio format.");
        }
        if (warnings.Count > 0)
        {
            // With several tracks in one gesture the question says which track it is about.
            var about = nameTheTrack ? $"“{deviceItem.Title ?? Path.GetFileName(deviceItem.FilePath)}”\n\n" : string.Empty;
            var confirm = new Views.ConfirmDialog("Sync to Library", about + string.Join("\n\n", warnings) + "\n\nSync anyway?", "Sync");
            if (!await confirm.ShowDialog<bool>(_window))
            {
                return false;
            }
        }

        var artist = SanitizeFolderName(string.IsNullOrWhiteSpace(deviceItem.Artist) ? "Unknown Artist" : deviceItem.Artist!);
        var album = SanitizeFolderName(string.IsNullOrWhiteSpace(deviceItem.Album) ? "Unknown Album" : deviceItem.Album!);
        var destDir = Path.Combine(App.FolderPath, artist, album);
        // Name the library copy from its tags when we have them - on-device files carry iTunes-style
        // 4-caps names (RLED.m4a) that would litter the library as gibberish.
        var baseName = !string.IsNullOrWhiteSpace(deviceItem.Title)
            ? SanitizeFolderName(deviceItem.Track is { } trackNo && trackNo > 0 ? $"{trackNo:00} - {deviceItem.Title}" : deviceItem.Title!)
            : Path.GetFileNameWithoutExtension(deviceItem.FilePath);
        var ext = Path.GetExtension(deviceItem.FilePath);
        var dest = Path.Combine(destDir, baseName + ext);
        for (int n = 2; File.Exists(dest); n++)
        {
            dest = Path.Combine(destDir, $"{baseName} ({n}){ext}");
        }

        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(destDir);
                File.Copy(deviceItem.FilePath, dest);
            });
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Reverse sync copy failed: {Source} -> {Dest}", deviceItem.FilePath, dest);
            UpdateMainStatus($"Couldn't copy “{deviceItem.Title}” — {ex.Message}");
            return false;
        }

        // Import directly (the folder watcher would eventually catch it, but the caller needs the
        // library item NOW for the Favorites/playlist step; LibraryContainsPath dedupes the echo).
        var item = FileScanner.CreateMediaItemFromPath(dest);
        if (item == null)
        {
            UpdateMainStatus($"Copied “{deviceItem.Title}” but couldn't import it.");
            return false;
        }
        _allItems.Add(item);
        await AnalyzeAllFilesAsync([item]);
        ApplyFilter();
        UpdateTitle();
        UpdateData();

        if (addToFavorites)
        {
            AddToFavorites(item);
        }
        else if (playlistId is { } pid)
        {
            AddTrackToPlaylist(pid, item);
        }

        _log.Information("Reverse-synced “{Title}” from {Device} -> {Dest}", deviceItem.Title, deviceItem.Source, dest);
        UpdateMainStatus($"Synced “{item.Title ?? deviceItem.Title}” to {(addToFavorites ? "Favorites" : playlistId != null ? "the playlist" : "your library")}.");
        return true;
    }

    /// <summary>FairPlay detection: the .m4p extension, or a 'drms' sample entry hiding inside an
    /// .m4a/.m4b container (the extension alone can't tell a purchased-protected file).</summary>
    internal static bool IsProtectedTrack(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        if (ext.Equals(".m4p", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) || ext.Equals(".m4b", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var f = TagLib.File.Create(filePath);
                return f.Properties.Codecs?.OfType<TagLib.IAudioCodec>().Any(c => c.Description?.Contains("drms", StringComparison.OrdinalIgnoreCase) == true) == true;
            }
            catch
            {
                return false;
            }
        }
        return false;
    }
}
