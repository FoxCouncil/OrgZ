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

/// <summary>Portable devices (iPod / Rockbox): connect/disconnect and every sync gesture.</summary>
internal partial class MainWindowViewModel
{
    private DeviceDetectionService? _deviceDetection;

    private readonly Dictionary<string, ConnectedDevice> _connectedDevices = new(StringComparer.OrdinalIgnoreCase);

    // One CTS per in-flight device library scan, keyed by mount path. HandleDeviceDisconnected cancels
    // it so a yanked (or hot-swapped) iPod's ReadLibraryAsync can't keep streaming batches into
    // _allItems after teardown - at a reused drive letter those rows would land in the NEXT iPod's view.
    private readonly Dictionary<string, CancellationTokenSource> _deviceScanCts = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    private ConnectedDevice? _selectedDevice;

    /// <summary>
    /// Whether the active playlist can sync to a connected, writable device - drives the
    /// header's Sync button. One authority: the device tier's own capability claim, the same
    /// gate the sidebar's Sync submenu uses.
    /// </summary>
    public bool CanSyncToIPod =>
        (SelectedSidebarItem?.PlaylistId != null || SelectedSidebarItem?.IsFavorites == true)
        && _connectedDevices.Values.Any(IsSyncTarget);

    /// <summary>A connected device we can sync a playlist's TRACKS to - the playlist itself is
    /// optional garnish (a tier without native playlists still gets the songs).</summary>
    private static bool IsSyncTarget(ConnectedDevice d) => IPodDevice.For(d).SupportsTrackAdd;

    /// <summary>What the row menus of this device's views say about it.</summary>
    private static DeviceMenuInfo MenuInfoFor(ConnectedDevice d) => new(d.ProductName, IPodDevice.For(d).SupportsTrackRemove);

    /// <summary>
    /// Syncs the active playlist (or Favorites) to a connected device: Rockbox → copy missing
    /// music + write the M3U; stock iPod → copy missing tracks + write a native playlist (binary
    /// iTunesDB on Hash58 generations, or the Nano 5G SQLite container on Hash72).
    /// </summary>
    [RelayCommand]
    private async Task SyncCurrentPlaylistToIPodAsync()
    {
        if (SelectedSidebarItem is not { } playlistItem || (playlistItem.PlaylistId is null && !playlistItem.IsFavorites))
        {
            return;
        }

        // Never guess between plugged-in iPods: one target syncs directly, several must be chosen
        // from - grabbing the first dictionary entry was a dangerous game.
        var targets = _connectedDevices.Values.Where(IsSyncTarget).ToList();
        if (targets.Count == 0)
        {
            UpdateMainStatus("No connected device can take this playlist.");
            return;
        }
        var device = targets[0];
        if (targets.Count > 1)
        {
            var name0 = string.IsNullOrWhiteSpace(playlistItem.Name) ? "this playlist" : $"“{playlistItem.Name}”";
            var picker = new Views.DevicePickerDialog(targets.Select(t => t.SidebarLabel).ToList(), title: "Sync Playlist", prompt: $"Sync {name0} to:");
            var chosen = await picker.ShowDialog<int?>(_window);
            if (chosen is not { } idx)
            {
                return;
            }
            device = targets[idx];
        }

        var name = string.IsNullOrWhiteSpace(playlistItem.Name) ? "Playlist" : playlistItem.Name;
        await SyncPlaylistToDeviceAsync(name, CollectCurrentViewBurnTracks(), device);
    }

    /// <summary>
    /// Syncs a playlist's tracks to any writable device through the <see cref="IPodDevice"/> abstraction:
    /// copies each track not already present (transcoding as the tier needs), then writes a native user
    /// playlist referencing all of them. Tier-agnostic - the Nano 5G SQLite, binary iTunesDB, and Rockbox
    /// filesystem paths all live behind <see cref="IPodDevice.AddTrackAsync"/> / <see cref="IPodDevice.CreatePlaylistAsync"/>.
    /// </summary>
    /// <summary>A null <paramref name="name"/> syncs the tracks with NO native playlist - the
    /// entire-library leg, which only fills the device's master list. <paramref name="isSelection"/>
    /// marks the tracks as a hand-picked selection (row menu > Sync) rather than the whole
    /// library, so the messages count the tracks and do not say "your library".</summary>
    private async Task SyncPlaylistToDeviceAsync(string? name, IReadOnlyList<MediaItem> tracks, ConnectedDevice device, bool isSelection = false)
    {
        using var volumeHold = DeviceVolumeHold.During(device.MountPath);
        var label = name ?? (isSelection ? $"{tracks.Count} tracks" : "Music Library");
        var quotedLabel = name is null && isSelection ? label : $"“{label}”";
        if (tracks.Count == 0)
        {
            UpdateMainStatus($"“{label}” is empty — nothing to sync.");
            return;
        }

        // Only the stock-iPod tiers transcode; Rockbox copies files as-is, so don't gate it on ffmpeg.
        var ffmpeg = ResolveFfmpeg();
        if (device.DeviceType == DeviceType.StockIPod && ffmpeg is null)
        {
            UpdateMainStatus("ffmpeg wasn't found — needed to transcode for the iPod.");
            return;
        }

        var ipod = IPodDevice.For(device);
        var deviceSource = $"device:{device.MountPath}";
        var onDevice = new DeviceTrackIdentity.DeviceMatcher(_allItems.Where(i => i.Source == deviceSource && !string.IsNullOrEmpty(i.FilePath)));

        // Opt-in (Settings > Services > Keep Running After OrgZ Closes): offer the tracks the
        // device is missing to the background service, which owns the copy from there - it
        // keeps running if OrgZ closes. Tracks only: a native playlist (on tiers that have
        // them) is written by the next in-app sync, which matches the already-copied tracks
        // and skips straight to the playlist write. Nested sub-syncs of a full device plan
        // (a sync scope already open on this device) never hand off - the plan owns the whole gesture.
        if (!_deviceSyncScopes.IsOpen(device.MountPath) && Settings.Get("OrgZ.Services.KeepAlive.IPodSync", false))
        {
            var missing = tracks.Where(t => !onDevice.Contains(t)).ToList();

            var progressPath = Path.Combine(Path.GetTempPath(), $"orgz-sync-{Guid.NewGuid():N}.jsonl");
            if (await TryHandOffSyncToServiceAsync(device.MountPath, missing,
                    (mount, ids) => Services.DeviceHelper.DeviceHelperClient.RunSyncAsync(mount, progressPath, ids),
                    keepAliveEnabled: true))
            {
                _log.Information("Sync of {Name} to {Device} handed to the background service ({Count} track(s))", label, device.MountPath, missing.Count);
                UpdateMainStatus($"Syncing {quotedLabel} to {device.Name} in the background — it keeps going even if OrgZ closes.");
                await ReattachToServiceJobsAsync();
                return;
            }
        }

        // One batch scope around the whole sync: tiers with deferrable per-write work (the Nano 5G's
        // full-CDB regeneration) rebuild once at the end instead of once per track.
        using var batch = ipod.BeginBatchWrite();
        var (ct, owns) = BeginSyncScope(device);

        var playlistItems = new List<MediaItem>(tracks.Count);   // matched-or-imported device items, in order
        int matched = 0, added = 0, failed = 0;

        // The pipeline: the USB copy is the only genuinely serial resource, so the host-side
        // work (ReplayGain analysis + transcode) runs a bounded window of workers AHEAD of the
        // device writer. On an all-FLAC library this turns per-track time from
        // transcode+copy into just copy.
        using var prepareGate = new SemaphoreSlim(SyncPrepareWorkers);
        var prepareTasks = new Task<string?>?[tracks.Count];
        int nextPrepare = 0;

        bool NeedsAdd(MediaItem t)
            => !onDevice.Contains(t) && !string.IsNullOrEmpty(t.FilePath) && File.Exists(t.FilePath);

        void StartPreparesThrough(int upTo)
        {
            for (; nextPrepare < tracks.Count && nextPrepare <= upTo; nextPrepare++)
            {
                var t = tracks[nextPrepare];
                prepareTasks[nextPrepare] = NeedsAdd(t)
                    ? PrepareTrackForDeviceAsync(ipod, t, ffmpeg ?? "ffmpeg", prepareGate, ct)
                    : null;
            }
        }

        // Nothing fits at all: say so before spending minutes transcoding tracks that can't land.
        var toAdd = tracks.Where(NeedsAdd).ToList();
        if (toAdd.Count > 0 && SmallestSize(toAdd) is { } smallest && FreeSpaceOn(device.MountPath) is { } free && free < smallest)
        {
            _log.Warning("Sync to {Device} skipped: {Free} bytes free, smallest track is {Smallest}", device.MountPath, free, smallest);
            UpdateMainStatus($"{device.Name} is full — free some room on it and sync again.");
            return;
        }

        BeginLcdBusy($"Syncing to {device.Name}");
        int didntFit = 0;
        try
        {
            for (int i = 0; i < tracks.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                StartPreparesThrough(i + SyncPrepareWorkers * 2);

                var t = tracks[i];
                if (onDevice.Match(t) is { } existing)
                {
                    playlistItems.Add(existing);
                    matched++;
                    continue;
                }
                if (string.IsNullOrEmpty(t.FilePath) || !File.Exists(t.FilePath))
                {
                    failed++;
                    continue;
                }
                try
                {
                    var preparedFile = prepareTasks[i] is { } prep ? await prep : null;
                    var deviceItem = await AddTrackToDeviceCoreAsync(ipod, t, ffmpeg ?? "ffmpeg", ct, i + 1, tracks.Count, preparedFile);
                    playlistItems.Add(deviceItem);
                    added++;
                }
                catch (Services.Nano5gNotSeededException)
                {
                    throw;   // no track will ever write - surface it once, don't tally 100 "failed"s
                }
                catch (OperationCanceledException)
                {
                    throw;   // cancellation stops the gesture - never counts as a per-track failure
                }
                catch (Exception ex) when (Services.IPodTrackImporter.IsDeviceFull(ex))
                {
                    // No later track will fit either, so stop here rather than failing once per track.
                    didntFit = tracks.Count - i;
                    _log.Warning("Sync to {Device} stopped: the device is full ({Added} added, {Left} left over)", device.MountPath, added, didntFit);
                    break;
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Sync: failed to add {Track} to {Device}", t.FilePath, device.MountPath);
                    failed++;
                }
            }

            if (playlistItems.Count == 0)
            {
                UpdateMainStatus(didntFit > 0
                    ? $"{device.Name} is full — nothing fits. Free some room on it and sync again."
                    : $"Couldn't sync any tracks to {device.Name}.");
                return;
            }

            // The playlist write is optional garnish: a tier without native playlists still got the
            // songs above, it just has nothing to hang the name on.
            if (name is not null && ipod.SupportsPlaylists)
            {
                SetLcdBusy($"Writing playlist “{name}”", 1);
                await ipod.CreatePlaylistAsync(name, playlistItems);

                // Reflect the new playlist in OrgZ's device tree right away.
                var pl = new DevicePlaylist { Name = name, Key = SanitizeFileName(name), TrackIds = playlistItems.Select(x => x.Id).ToList() };
                PublishDevicePlaylists(device, WithPlaylist(LatestDevicePlaylists(device), pl));
            }

            IPodArtworkReader.Invalidate(device.MountPath);
            device.SetSpaceFrom(_allItems.Where(i => i.Source == deviceSource));
            ApplyFilter();

            _log.Information("Synced playlist {Name} to {Device}: matched={Matched} added={Added} failed={Failed} total={Total} nativePlaylist={Native}", label, device.MountPath, matched, added, failed, playlistItems.Count, name is not null && ipod.SupportsPlaylists);
            if (didntFit > 0)
            {
                UpdateMainStatus($"{device.Name} is full — {added} track(s) added, {didntFit} didn't fit.");
                return;
            }
            UpdateMainStatus(name is null && isSelection
                ? $"Synced {playlistItems.Count} track(s) to {device.Name} — {added} new."
                : name is null
                ? $"Synced your library to {device.Name} — {playlistItems.Count} track(s), {added} new."
                : ipod.SupportsPlaylists
                ? $"Synced “{name}” to {device.Name} — {playlistItems.Count} track(s), {added} new."
                : $"Synced “{name}”'s tracks to {device.Name} — {added} new (no playlists on this device).");
        }
        catch (Services.Nano5gNotSeededException ex)
        {
            _log.Warning("Sync to {Device} skipped: {Reason}", device.Name, ex.Message);
            UpdateMainStatus(ex.Message);
        }
        catch (OperationCanceledException)
        {
            if (!owns)
            {
                throw;   // a full device sync owns this gesture - let it stop everything
            }
            _log.Information("Sync of {Name} to {Device} cancelled after {Added} added", label, device.MountPath, added);
            UpdateMainStatus($"Sync cancelled — {added} track(s) made it to {device.Name}.");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Sync to {Device} failed", device.Name);
            UpdateMainStatus($"Sync failed: {ex.Message}");
        }
        finally
        {
            // Prepared-but-unconsumed temps (cancel or failure mid-run) are ours to delete -
            // consumed ones were deleted by the import. Still-running prepares clean up via a
            // continuation once their ffmpeg exits (they share this sync's token).
            foreach (var task in prepareTasks)
            {
                if (task is null)
                {
                    continue;
                }
                if (task.IsCompleted)
                {
                    if (task.Status == TaskStatus.RanToCompletion && task.Result is { } temp)
                    {
                        try { File.Delete(temp); } catch { /* best-effort temp cleanup */ }
                    }
                }
                else
                {
                    _ = task.ContinueWith(static t =>
                    {
                        _ = t.Exception;   // observe, so a faulted prepare never trips the unobserved handler
                        if (t.Status == TaskStatus.RanToCompletion && t.Result is { } temp)
                        {
                            try { File.Delete(temp); } catch { /* best-effort temp cleanup */ }
                        }
                    }, TaskScheduler.Default);
                }
            }

            EndSyncScope(device, owns);
            EndLcdBusy();
        }
    }

    /// <summary>
    /// The checks found something the device can fix in place: covers claimed but not stored get
    /// rendered back from the library files; art stored once per track gets de-duplicated. Each
    /// repair runs only when its check fired, and the device is checked again afterwards so the
    /// status line reports the state it was left in, not the state before.
    /// </summary>
    private async Task<Services.DeviceLimits.VerificationReport> RepairWhatTheChecksFoundAsync(
        ConnectedDevice dev, IPodDevice ipod, Services.DeviceLimits.VerificationReport report, CancellationToken ct)
    {
        bool repaired = false;

        if (report.Findings.Any(f => f.Id == "artwork-claims-have-entries" && f.Level == Services.DeviceLimits.FindingLevel.Failed))
        {
            var ffmpeg = ResolveFfmpeg();
            if (ffmpeg is not null)
            {
                var library = _allItems.Where(i => IsLocalLibraryFile(i) && !string.IsNullOrEmpty(i.FilePath)).ToList();
                var byDbid = library.ToDictionary(i => DeviceTrackIdentity.DbidFor(i.FilePath!), i => i.FilePath!);
                var byKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in library)
                {
                    var key = DeviceTrackIdentity.StrictKey(item);
                    if (key.Length > 0)
                    {
                        byKey.TryAdd(key, item.FilePath!);
                    }
                }

                SetLcdBusy($"Restoring cover art on {dev.Name}", 0);
                var restored = await ipod.RestoreArtworkAsync(ffmpeg, missing =>
                    byDbid.TryGetValue(missing.Dbid, out var path) ? path
                    : byKey.GetValueOrDefault(DeviceTrackIdentity.StrictKey(missing.Artist, missing.Title, missing.Album, TimeSpan.FromMilliseconds(missing.LengthMs))), ct);
                _log.Information("Restored cover art on {Count} track(s) on {Device}", restored, dev.MountPath);
                repaired |= restored > 0;
            }
        }

        if (report.Findings.Any(f => f.Id == "artwork-stored-once-per-cover" && f.Level == Services.DeviceLimits.FindingLevel.Warning))
        {
            var freed = await ipod.CompactArtworkAsync((stage, f) => SetLcdBusy($"{stage} on {dev.Name}", f), ct);
            _log.Information("Compacted cover art on {Device}: {Bytes} bytes freed", dev.MountPath, freed);
            IPodArtworkReader.Invalidate(dev.MountPath);
            repaired = true;
        }

        return repaired
            ? await Task.Run(() => Services.DeviceLimits.DeviceVerifier.Verify(dev), CancellationToken.None)
            : report;
    }

    /// <summary>Workers for the host-side prepare stage of a sync. ffmpeg saturates cores
    /// quickly, and past the USB copy rate more workers only pile up temp files.</summary>
    internal static int SyncPrepareWorkers { get; } = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);

    /// <summary>
    /// One pipeline worker: ReplayGain-analyze the LIBRARY file if it never was (permanent, same
    /// as the serial path did), then the tier's host-side transcode. Gated so at most
    /// <see cref="SyncPrepareWorkers"/> ffmpeg processes run at once.
    /// </summary>
    private async Task<string?> PrepareTrackForDeviceAsync(IPodDevice ipod, MediaItem track, string ffmpeg, SemaphoreSlim gate, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (track.ReplayGainTrackGainDb is null && !string.IsNullOrEmpty(track.FilePath) && File.Exists(track.FilePath)
                && track.Source?.StartsWith("device:", StringComparison.Ordinal) != true)
            {
                var gain = await ReplayGainService.ComputeAndTagAsync(track.FilePath, ffmpeg, ct);
                if (gain is { } g)
                {
                    track.ReplayGainTrackGainDb = g;
                    FireAndForget(Task.Run(() => MediaCache.UpdateReplayGain(track.Id, g), CancellationToken.None), "replay-gain persist");
                }
            }

            return await ipod.PrepareTrackAsync(track, ffmpeg, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The playlists a plan means right now: every one in the library when it says "all", else the
    /// ids it named. Resolved on each sync, so a playlist made after the plan was saved is
    /// included rather than silently skipped.
    /// </summary>
    internal static List<int> PlaylistIdsFor(SyncPlan plan, IPodDevice ipod)
        => !ipod.SupportsPlaylists ? []
            : plan.SyncsAllPlaylists
                ? PlaylistStore.LoadAllPlaylists().Select(p => p.Id).ToList()
                : plan.PlaylistIds;

    /// <summary>Whether the device shown in the info bar can take a podcast sync - the tier's own claim.</summary>
    public bool CanSyncPodcasts
    {
        get
        {
            var dev = DeviceForSidebarItem(SelectedSidebarItem);
            return dev is not null && IPodDevice.For(dev).SupportsPodcasts;
        }
    }

    /// <summary>Whether the shown device can take any sync - the header Sync button's gate.</summary>
    public bool CanSyncToDevice
    {
        get
        {
            var dev = DeviceForSidebarItem(SelectedSidebarItem);
            if (dev is null)
            {
                return false;
            }
            return CanSyncTo(dev);
        }
    }

    /// <summary>Whether a device can take any sync. The header buttons and the sidebar menu both ask here.</summary>
    internal static bool CanSyncTo(ConnectedDevice device)
    {
        var ipod = IPodDevice.For(device);

        // Taking tracks is what makes a device syncable. Asking only about podcasts,
        // audiobooks and playlists hid Sync and Sync Settings on a Shuffle, which has none of
        // those concepts and still happily takes songs.
        return ipod.SupportsTrackAdd || ipod.SupportsPodcasts || ipod.SupportsAudiobooks || ipod.SupportsPlaylists;
    }

    /// <summary>Header Sync button: the unified sync for the device shown in the info bar.</summary>
    [RelayCommand]
    private async Task SyncSelectedDevice() => await SyncDeviceAsync(SelectedSidebarItem);

    /// <summary>Header Sync Settings button: opens the plan without waiting for a first sync.</summary>
    [RelayCommand]
    private async Task SyncSelectedDeviceSettings() => await SyncDeviceAsync(SelectedSidebarItem, forceSettings: true);

    /// <summary>
    /// The one Sync gesture (device right-click > Sync). First run - or any device with no saved
    /// plan - opens the settings dialog; after that, runs the saved plan straight. Passing
    /// <paramref name="forceSettings"/> always opens the dialog (the "Sync Settings..." entry).
    /// </summary>
    internal async Task SyncDeviceAsync(SidebarItem? item, bool forceSettings = false)
    {
        var dev = DeviceForSidebarItem(item);
        if (dev is null)
        {
            // A limbo device (ejected by iTunes/AMDS but still on the USB tree) lands here -
            // saying nothing made the button look broken.
            UpdateMainStatus("No device selected to sync — if it was just ejected, replug it.");
            return;
        }

        var plan = SyncPlanStore.Load(dev);
        if (plan is null || forceSettings)
        {
            plan = await EditSyncPlanAsync(dev);
            if (plan is null)
            {
                return;   // cancelled
            }
        }

        await RunSyncPlanAsync(dev, plan);
    }

    /// <summary>Opens the sync-settings dialog for a device, persisting the result on Save. Null on cancel.</summary>
    private async Task<SyncPlan?> EditSyncPlanAsync(ConnectedDevice dev)
    {
        var ipod = IPodDevice.For(dev);
        var playlists = await Task.Run(() => PlaylistStore.LoadAllPlaylists().Select(p => (p.Id, p.Name)).ToList());
        var current = SyncPlanStore.Load(dev) ?? new SyncPlan();

        var dialog = new Views.SyncSettingsDialog(
            dev.Name, ipod.SupportsPodcasts, ipod.SupportsAudiobooks, ipod.SupportsPlaylists, ipod.SupportsTrackAdd, playlists, current);
        var result = await dialog.ShowDialog<SyncPlan?>(_window);
        if (result is null)
        {
            return null;
        }

        SyncPlanStore.Save(dev, result);
        return result;
    }

    /// <summary>
    /// Runs a device's whole saved plan under one batch scope, so a Nano 5G regenerates its
    /// compressed CDB a single time across podcasts + audiobooks + every playlist, not once each.
    /// Each component honors the tier's own capability claim, so a stale plan can't push a kind the
    /// device can't carry.
    /// </summary>
    private async Task RunSyncPlanAsync(ConnectedDevice dev, SyncPlan plan)
    {
        using var volumeHold = DeviceVolumeHold.During(dev.MountPath);
        if (!plan.SyncsAnything)
        {
            UpdateMainStatus($"Nothing selected to sync to {dev.Name} — open Sync Settings to choose.");
            return;
        }

        if (!DeviceStillConnected(dev))
        {
            UpdateMainStatus($"{dev.Name} was disconnected — sync cancelled.");
            return;
        }

        var ipod = IPodDevice.For(dev);
        var (ct, owns) = BeginSyncScope(dev);   // one Cancel X press stops the WHOLE plan, not one sub-sync

        try
        {
            // Refresh the device's library from disk first, so add-dedup and the mirror pass match against
            // what's actually on the device - a stale in-memory view was writing duplicate copies of tracks
            // (random on-device filenames + always-insert), and mirror needs the true device set to prune.
            await ReloadStockIPodLibraryAsync(dev);

            // Snapshot the UI-bound _allItems on this (UI) thread before any Task.Run below reads it.
            var itemById = BuildItemLookup();

            // Preflight: measure the device against its limits before writing a byte. Problems that are
            // already there (a file at the FAT32 ceiling, rows with no media type) are reported now
            // rather than discovered after hours of copying; the repair pass and the write paths
            // below deal with the ones they can, and the post-sync check says what's left.
            var preflight = await Task.Run(() => Services.DeviceLimits.DeviceVerifier.Preflight(dev, 0, 0), ct);
            if (preflight.Worst != Services.DeviceLimits.FindingLevel.Ok)
            {
                UpdateMainStatus($"Before sync, {dev.Name}: {preflight.Summary()}");
            }

            // Block-scoped using (not `using var`): the batch's Dispose - which flushes/regenerates
            // the CDB - runs inside the try, so if it throws on a dead mount the catch below owns it.
            using (var batch = ipod.BeginBatchWrite())
            {
                // Heal rows written by older OrgZ builds before adding anything - it rides this
                // batch's single commit, so an already-full iPod is fixed without re-copying.
                var healed = await ipod.RepairLibraryAsync(ct);
                if (healed > 0)
                {
                    UpdateMainStatus($"Repaired {healed} track(s) already on {dev.Name} so they show in its menus.");
                }

                ct.ThrowIfCancellationRequested();
                if (plan.Podcasts && ipod.SupportsPodcasts)
                {
                    await SyncPodcastsToDeviceAsync(dev, ipod);
                }

                ct.ThrowIfCancellationRequested();
                if (plan.Audiobooks && ipod.SupportsAudiobooks)
                {
                    await SyncAudiobooksToDeviceAsync(dev, ipod);
                }

                ct.ThrowIfCancellationRequested();
                if (plan.EntireLibrary && ipod.SupportsTrackAdd)
                {
                    var music = _allItems.Where(i => IsLocalLibraryFile(i) && i.Kind == MediaKind.Music).ToList();
                    _log.Information("Entire-library sync leg for {Device}: {Count} local music track(s)", dev.MountPath, music.Count);
                    if (music.Count == 0)
                    {
                        UpdateMainStatus("No local music in the library to sync.");
                    }
                    else if (EntireLibraryFitsOrExplain(dev, music))
                    {
                        // No playlist name: the library sync fills the device's master list only;
                        // native playlists come from the selections below.
                        await SyncPlaylistToDeviceAsync(null, music, dev);
                    }
                }

                ct.ThrowIfCancellationRequested();
                if (plan.SyncsFavorites && ipod.SupportsTrackAdd)
                {
                    var favorites = FavoriteMusicFiles();
                    if (favorites.Count > 0)
                    {
                        await SyncPlaylistToDeviceAsync("Favorites", favorites, dev);
                    }
                }

                var plannedPlaylists = await Task.Run(() => PlaylistIdsFor(plan, ipod));
                if (plannedPlaylists.Count > 0 && ipod.SupportsTrackAdd)
                {
                    var nameById = await Task.Run(() => PlaylistStore.LoadAllPlaylists().ToDictionary(p => p.Id, p => p.Name));
                    foreach (var pid in plannedPlaylists)
                    {
                        var tracks = await Task.Run(() => GetPlaylistMediaItems(pid, itemById));
                        if (tracks.Count > 0)
                        {
                            await SyncPlaylistToDeviceAsync(nameById.GetValueOrDefault(pid, "Playlist"), tracks, dev);
                        }
                    }
                }

                // Sync means the device ends up matching the plan: music and playlists no longer selected -
                // a deleted playlist included - are removed, after the user confirms. Runs last, inside the
                // same batch, so removals join the single CDB regen.
                await MirrorRemoveAsync(dev, ipod, plan);
            }

            // The batch has committed: read the device back and check what a per-track view can't see -
            // every music row typed, every art claim backed, every playlist entry resolving, no file at
            // the FAT32 ceiling, no folder at the entry limit, the database within what the model loads.
            var verified = await Task.Run(() => Services.DeviceLimits.DeviceVerifier.Verify(dev), CancellationToken.None);
            verified = await RepairWhatTheChecksFoundAsync(dev, ipod, verified, ct);
            UpdateMainStatus(verified.Worst switch
            {
                Services.DeviceLimits.FindingLevel.Failed => $"Sync to {dev.Name} finished, but a check failed: {verified.Summary()}",
                Services.DeviceLimits.FindingLevel.Warning => $"Sync to {dev.Name} complete. {verified.Summary()}",
                _ => $"Sync to {dev.Name} complete - device checks passed.",
            });
        }
        catch (OperationCanceledException)
        {
            _log.Information("Sync plan for {Device} cancelled", dev.MountPath);
            UpdateMainStatus($"Sync to {dev.Name} cancelled.");
        }
        catch (Exception ex) when (!DeviceStillConnected(dev))
        {
            // The cable came out mid-sync - the writes now hit a dead mount and throw. Stop
            // rather than crash or grind against a volume that no longer exists.
            _log.Warning(ex, "Sync aborted — {Device} disconnected mid-sync", dev.MountPath);
            UpdateMainStatus($"{dev.Name} was disconnected — sync stopped.");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Sync to {Device} failed", dev.MountPath);
            UpdateMainStatus($"Sync to {dev.Name} failed: {ex.Message}");
        }
        finally
        {
            EndSyncScope(dev, owns);
        }
    }

    /// <summary>
    /// Cheap liveness check for a mounted device: false once its volume has vanished (the cable
    /// was pulled). Used to bail a sync early and to classify a mid-sync exception as an unplug
    /// rather than a real failure.
    /// </summary>
    private static bool DeviceStillConnected(ConnectedDevice dev)
        => string.IsNullOrEmpty(dev.MountPath) || Directory.Exists(dev.MountPath);

    /// <summary>
    /// The auto-sync (mirror) removal pass: makes the device MATCH the plan by pruning what's no
    /// longer selected. The keep-set is everything the plan puts on the device - Favorites, each
    /// selected playlist, and (when selected) the library's audiobooks - keyed by artist+title.
    /// Device music and audiobooks not in it are removed, plus all device podcasts when podcasts are
    /// deselected. Untagged tracks (no match key) are always left alone. Removal is confirmed first
    /// (it can't be undone short of re-syncing) and runs inside the caller's batch scope, so a Nano 5G
    /// regenerates its CDB once for the whole add+remove pass.
    /// </summary>
    /// <summary>
    /// The device entries a mirror sync should remove: those whose artist+title match key is NOT in
    /// the keep-set. Untagged tracks (empty key) are never removed - we can't prove they were
    /// deselected. Pure and testable; callers pass the already-kind-filtered device tracks.
    /// </summary>
    /// <summary>Headroom the preflight refuses to eat into: the device needs working space for
    /// its own databases and the copy-then-rename staging writes.</summary>
    internal const long SyncFreeSpaceMarginBytes = 200L * 1024 * 1024;

    /// <summary>
    /// Pure capacity check: do <paramref name="bytesToAdd"/> more bytes fit in
    /// <paramref name="freeBytes"/> with the margin intact? Transcoded sizes aren't knowable up
    /// front, so the source file size stands in - close for copies, conservative for FLAC-&gt;ALAC.
    /// A non-positive freeBytes means the free space is unknown; the sync proceeds rather than
    /// refusing on missing data.
    /// </summary>
    internal static bool FitsOnDevice(long freeBytes, long bytesToAdd)
        => freeBytes <= 0 || bytesToAdd <= freeBytes - SyncFreeSpaceMarginBytes;

    /// <summary>Sums the on-disk size of the tracks not already on the device.</summary>
    internal static long BytesMissingFromDevice(IEnumerable<MediaItem> tracks, DeviceTrackIdentity.DeviceMatcher onDevice)
    {
        long total = 0;
        foreach (var t in tracks)
        {
            if (!onDevice.Contains(t))
            {
                total += t.FileSize ?? 0;
            }
        }
        return total;
    }

    /// <summary>True when the whole-library sync fits on the device; otherwise reports how far
    /// short it falls and skips the leg (podcasts/audiobooks/playlists still run).</summary>
    private bool EntireLibraryFitsOrExplain(ConnectedDevice dev, IReadOnlyList<MediaItem> music)
    {
        var deviceSource = $"device:{dev.MountPath}";
        var needed = BytesMissingFromDevice(music, new DeviceTrackIdentity.DeviceMatcher(_allItems.Where(i => i.Source == deviceSource)));
        if (FitsOnDevice(dev.FreeSpace, needed))
        {
            return true;
        }

        var (needSize, needUnit, _) = Helpers.FormatHelper.ReduceBytes(needed);
        _log.Warning("Entire-library sync to {Device} skipped: needs ~{Needed} bytes, {Free} free", dev.MountPath, needed, dev.FreeSpace);
        UpdateMainStatus($"Your library needs ~{needSize:0.#} {needUnit} but {dev.Name} only has {dev.FreeSpaceLabel} free — entire-library sync skipped.");
        return false;
    }

    /// <summary>The size of the smallest track's file, or null when none can be measured.</summary>
    private static long? SmallestSize(IEnumerable<MediaItem> tracks)
    {
        long? smallest = null;
        foreach (var t in tracks)
        {
            try
            {
                var length = new FileInfo(t.FilePath!).Length;
                smallest = smallest is { } s ? Math.Min(s, length) : length;
            }
            catch
            {
                // unreadable: the sync's own per-track handling reports it
            }
        }
        return smallest;
    }

    /// <summary>Free bytes on the device right now, or null when the drive can't be asked.</summary>
    private static long? FreeSpaceOn(string mountPath)
    {
        try
        {
            return new DriveInfo(mountPath).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The device's playlists with <paramref name="added"/> in place of the one it replaces. A playlist read off
    /// the device is keyed by its id there ("MHYP:42"), while the one a sync just wrote is keyed by its name, so
    /// matching on the key alone listed the same playlist twice in the sidebar until the next full scan.
    /// </summary>
    internal static List<DevicePlaylist> WithPlaylist(IEnumerable<DevicePlaylist> existing, DevicePlaylist added)
        => existing
            .Where(e => !e.Key.Equals(added.Key, StringComparison.OrdinalIgnoreCase)
                     && !e.Name.Equals(added.Name, StringComparison.OrdinalIgnoreCase))
            .Append(added)
            .ToList();

    internal static List<MediaItem> MirrorRemovals(IEnumerable<MediaItem> deviceTracks, DeviceTrackIdentity.KeepSet keep)
        => deviceTracks.Where(i => DeviceTrackIdentity.KeepSet.IsIdentifiable(i) && !keep.Covers(i)).ToList();

    private async Task MirrorRemoveAsync(ConnectedDevice dev, IPodDevice ipod, SyncPlan plan)
    {
        // Snapshots on the UI thread (the live collections belong to it); everything heavy after that runs in
        // the background. Hashing every library path and checking every device track against them is
        // seconds of work on a big library, and on the UI thread it froze the window before the prompt.
        var deviceSource = $"device:{dev.MountPath}";
        var library = _allItems.ToList();
        var favorites = plan.SyncsFavorites ? FavoriteMusicFiles() : [];
        var keepLookup = BuildItemLookup();

        var toRemove = await Task.Run(() =>
        {
            var keep = new DeviceTrackIdentity.KeepSet();

            if (plan.EntireLibrary)
            {
                foreach (var m in library.Where(i => IsLocalLibraryFile(i) && i.Kind == MediaKind.Music))
                {
                    keep.Add(m);
                }
            }
            foreach (var f in favorites)
            {
                keep.Add(f);
            }
            foreach (var pid in PlaylistIdsFor(plan, ipod))
            {
                foreach (var t in GetPlaylistMediaItems(pid, keepLookup))
                {
                    keep.Add(t);
                }
            }
            if (plan.Audiobooks)
            {
                foreach (var a in library.Where(i => IsLocalLibraryFile(i) && i.Kind == MediaKind.Audiobook))
                {
                    keep.Add(a);
                }
            }

            // What the mirror prunes: always music + audiobooks (keep-sets come from the library), and
            // podcasts only when they're deselected entirely - pruning stale episodes WHILE subscribed
            // needs the downloaded-episode enumeration and is a follow-up.
            var prune = library.Where(i =>
                i.Source == deviceSource &&
                (i.Kind == MediaKind.Music || i.Kind == MediaKind.Audiobook || (i.Kind == MediaKind.Podcast && !plan.Podcasts)));
            return MirrorRemovals(prune, keep);
        });

        // Orphaned playlists: device playlists the plan no longer names. Favorites (when selected) and
        // the Podcasts container are protected here; the master/Library list is protected by the tier.
        var keepNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Podcasts" };
        if (plan.SyncsFavorites)
        {
            keepNames.Add("Favorites");
        }
        var keptPlaylists = await Task.Run(() => PlaylistIdsFor(plan, ipod));
        if (keptPlaylists.Count > 0)
        {
            var nameById = await Task.Run(() => PlaylistStore.LoadAllPlaylists().ToDictionary(p => p.Id, p => p.Name));
            foreach (var pid in keptPlaylists)
            {
                if (nameById.TryGetValue(pid, out var n)) { keepNames.Add(n); }
            }
        }
        var orphanPlaylists = dev.Playlists.Where(p => !keepNames.Contains(p.Name)).ToList();

        if (toRemove.Count == 0 && orphanPlaylists.Count == 0)
        {
            return;
        }

        var parts = new List<string>();
        if (toRemove.Count > 0)       { parts.Add($"{toRemove.Count} track(s)"); }
        if (orphanPlaylists.Count > 0) { parts.Add($"{orphanPlaylists.Count} playlist(s)"); }
        var confirm = new Views.ConfirmDialog(
            "Auto-sync",
            $"Remove {string.Join(" and ", parts)} from {dev.Name} that are no longer selected?",
            "Remove");
        if (!await confirm.ShowDialog<bool>(_window))
        {
            return;   // kept - this sync stays additive
        }

        // Shown on the LCD's second row as it goes - removing hundreds of tracks takes a while, and a sync
        // that goes quiet looks like one that has stopped.
        int removed = 0;
        int steps = toRemove.Count + orphanPlaylists.Count;
        var gone = new HashSet<MediaItem>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < toRemove.Count; i++)
        {
            var item = toRemove[i];
            SetLcdBusy($"Removing “{item.Title}”", (double)i / steps);
            try
            {
                await ipod.RemoveTrackAsync(item);
                gone.Add(item);
                removed++;
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Mirror sync: failed to remove {Track} from {Device}", item.Title, dev.MountPath);
            }
        }
        // One pass over the library, not one per removed track.
        _allItems.RemoveAll(gone.Contains);

        for (int i = 0; i < orphanPlaylists.Count; i++)
        {
            var pl = orphanPlaylists[i];
            SetLcdBusy($"Removing playlist “{pl.Name}”", (double)(toRemove.Count + i) / steps);
            try
            {
                await ipod.RemovePlaylistAsync(pl.Name);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Mirror sync: failed to remove playlist {Name} from {Device}", pl.Name, dev.MountPath);
            }
        }

        if (removed > 0 || orphanPlaylists.Count > 0)
        {
            dev.SetSpaceFrom(_allItems.Where(i => i.Source == deviceSource));
            if (orphanPlaylists.Count > 0)
            {
                PublishDevicePlaylists(dev, dev.Playlists.Where(p => keepNames.Contains(p.Name)).ToList());
            }
            ApplyFilter();
            _log.Information("Mirror sync removed {Tracks} track(s) and {Playlists} playlist(s) from {Device}", removed, orphanPlaylists.Count, dev.MountPath);
        }
    }

    /// <summary>
    /// Syncs the library's audiobooks to a device as AUDIOBOOKS. Each import auto-detects the kind
    /// (media_type/media_kind 8) inside the importer; already-present books are skipped by
    /// artist+title match. No playlist - books stand on their own in the device's Audiobooks menu.
    /// </summary>
    private async Task SyncAudiobooksToDeviceAsync(ConnectedDevice dev, IPodDevice ipod)
    {
        using var volumeHold = DeviceVolumeHold.During(dev.MountPath);
        var books = _allItems
            .Where(i => IsLocalLibraryFile(i) && i.Kind == MediaKind.Audiobook)
            .ToList();
        if (books.Count == 0)
        {
            UpdateMainStatus("No audiobooks in your library to sync.");
            return;
        }

        var ffmpeg = ResolveFfmpeg();
        if (dev.DeviceType == DeviceType.StockIPod && ffmpeg is null)
        {
            UpdateMainStatus("ffmpeg wasn't found — needed to import audiobooks onto the iPod.");
            return;
        }

        var deviceSource = $"device:{dev.MountPath}";
        var present = new DeviceTrackIdentity.DeviceMatcher(_allItems.Where(i => i.Source == deviceSource && !string.IsNullOrEmpty(i.FilePath)));

        BeginLcdBusy($"Syncing audiobooks to {dev.Name}");
        var (ct, owns) = BeginSyncScope(dev);
        int added = 0, skipped = 0, failed = 0;
        try
        {
            for (int i = 0; i < books.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var b = books[i];
                if (present.Contains(b))
                {
                    skipped++;
                    continue;
                }
                if (string.IsNullOrEmpty(b.FilePath) || !File.Exists(b.FilePath))
                {
                    failed++;
                    continue;
                }
                try
                {
                    await AddTrackToDeviceCoreAsync(ipod, b, ffmpeg ?? "ffmpeg", ct, i + 1, books.Count);
                    added++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Audiobook sync: failed to add {Book} to {Device}", b.FilePath, dev.MountPath);
                    failed++;
                }
            }

            IPodArtworkReader.Invalidate(dev.MountPath);
            dev.SetSpaceFrom(_allItems.Where(i => i.Source == deviceSource));
            ApplyFilter();
            _log.Information("Synced audiobooks to {Device}: added={Added} skipped={Skipped} failed={Failed}", dev.MountPath, added, skipped, failed);
            UpdateMainStatus($"Synced audiobooks to {dev.Name} — {added} new, {skipped} already there.");
        }
        catch (OperationCanceledException)
        {
            if (!owns)
            {
                throw;
            }
            UpdateMainStatus($"Audiobook sync cancelled — {added} made it to {dev.Name}.");
        }
        finally
        {
            EndSyncScope(dev, owns);
            EndLcdBusy();
        }
    }

    // Per-show sync window: the newest N unplayed downloads of EACH show. (The old global
    // newest-5 cap predated on-hardware verification of the podcast format; per-show keeps
    // a chatty daily show from starving everything else, and finished episodes never ride.)
    private const int PodcastSyncPerShowCap = 10;

    /// <summary>
    /// Syncs DOWNLOADED podcast episodes to a connected iPod through the <see cref="IPodDevice"/>
    /// abstraction, which picks the right format + database for the model (binary iTunesDB, Nano 5G
    /// SQLite, or Rockbox filesystem). Selection is per show: the newest
    /// <see cref="PodcastSyncPerShowCap"/> unplayed downloads of each feed under
    /// {library}/.podcasts/{feedId}/. Afterwards, episodes of SUBSCRIBED shows that are no longer
    /// downloaded locally (retention pruned them, or they finished) are removed from the device;
    /// shows OrgZ isn't subscribed to - an iTunes-managed feed, say - are never touched.
    /// </summary>
    private async Task SyncPodcastsToDeviceAsync(ConnectedDevice dev, IPodDevice ipod)
    {
        using var volumeHold = DeviceVolumeHold.During(dev.MountPath);

        // Show covers, fetched once per feed into temp files and deleted when this sync is over.
        using var showArt = new ShowArtFiles();
        var root = App.FolderPath;
        if (string.IsNullOrWhiteSpace(root))
        {
            UpdateMainStatus("No library folder set.");
            return;
        }

        var podcastsDir = Path.Combine(root, ".podcasts");
        if (!Directory.Exists(podcastsDir))
        {
            UpdateMainStatus("No downloaded podcasts to sync.");
            return;
        }

        var subs = Services.Podcast.PodcastCache.GetSubscriptions().ToDictionary(s => s.FeedId);
        var ffmpeg = ResolveFfmpeg();   // only used for non-MP3/AAC episodes; most pass straight through

        BeginLcdBusy($"Syncing podcasts to {dev.Name}");
        int added = 0;
        int pruned = 0;
        List<PodcastPush> episodes;
        HashSet<string> localKeys;
        try
        {
            // Gather per-show selections off the UI thread. localKeys carries EVERY downloaded
            // episode's "{show}\n{title}" - the prune step below matches device rows against it.
            (episodes, localKeys) = await Task.Run(() =>
            {
                var pushes = new List<PodcastPush>();
                var allKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var feedDir in Directory.EnumerateDirectories(podcastsDir))
                {
                    if (!long.TryParse(Path.GetFileName(feedDir), out var feedId))
                    {
                        continue;
                    }
                    subs.TryGetValue(feedId, out var sub);
                    var show = sub?.Title ?? "Podcast";

                    // Downloaded files are named {episodeId}; map back to the local RSS feed cache
                    // (offline) once per feed for the real publish date + episode title.
                    var pubMap = new Dictionary<long, DateTime>();
                    var rssTitles = new Dictionary<long, string>();
                    var rssSeconds = new Dictionary<long, int>();
                    foreach (var ep in Services.Podcast.PodcastIndexClient.GetCachedEpisodesByFeedId(feedId) ?? [])
                    {
                        if (ep.DatePublishedEpoch > 0) { pubMap[ep.Id] = DateTimeOffset.FromUnixTimeSeconds(ep.DatePublishedEpoch).UtcDateTime; }
                        if (!string.IsNullOrWhiteSpace(ep.Title)) { rssTitles[ep.Id] = ep.Title!; }
                        if (ep.DurationSec > 0) { rssSeconds[ep.Id] = ep.DurationSec; }
                    }

                    var perFeed = new List<(PodcastPush Push, DateTime Pub, bool Played)>();
                    foreach (var file in Directory.EnumerateFiles(feedDir))
                    {
                        if (file.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var haveEpId = long.TryParse(Path.GetFileNameWithoutExtension(file), out var epId);

                        // Title precedence: the file's own ID3 tag, then the RSS episode title (so
                        // tagless MP3s don't surface as their bare numeric id), then the filename.
                        var title = Path.GetFileNameWithoutExtension(file);
                        var lengthMs = 0;
                        string? desc = null;
                        try
                        {
                            using var tf = TagLib.File.Create(file);
                            if (!string.IsNullOrWhiteSpace(tf.Tag.Title)) { title = tf.Tag.Title; }
                            lengthMs = (int)tf.Properties.Duration.TotalMilliseconds;
                            desc = tf.Tag.Comment;
                        }
                        catch
                        {
                            // tagless file - fall back to the RSS title / filename, and the feed's length below
                        }

                        // A length of zero reaches the device as an episode that shows 0:00 and
                        // cannot be scrubbed. The feed states a length for most episodes.
                        lengthMs = Services.Podcast.EpisodeLength.Milliseconds(lengthMs, haveEpId && rssSeconds.TryGetValue(epId, out var feedSeconds) ? feedSeconds : 0);
                        if (haveEpId && title == epId.ToString() && rssTitles.TryGetValue(epId, out var rssTitle))
                        {
                            title = rssTitle;
                        }

                        allKeys.Add($"{show}\n{title}");

                        var coverPath = showArt.For(feedId, sub?.ImageUrl);

                        var mtime = File.GetLastWriteTimeUtc(file);
                        var pubDate = haveEpId && pubMap.TryGetValue(epId, out var pd) ? pd : mtime;
                        var played = haveEpId
                            && Services.Podcast.PodcastCache.GetListenPosition(epId) is { Completed: true };

                        perFeed.Add((new PodcastPush(file, title, show, desc, sub?.FeedUrl, pubDate, lengthMs, coverPath), pubDate, played));
                    }

                    pushes.AddRange(perFeed
                        .Where(e => !e.Played)
                        .OrderByDescending(e => e.Pub)
                        .Take(PodcastSyncPerShowCap)
                        .Select(e => e.Push));
                }

                return (pushes, allKeys);
            });

            if (episodes.Count > 0)
            {
                added = await ipod.AddPodcastsAsync(episodes, ffmpeg ?? "ffmpeg",
                    (done, total) => SetLcdBusy($"Copying episode {done} of {total} to {dev.Name}…", total == 0 ? 0.6 : (double)done / total));
            }

            // Mirror pruning within SUBSCRIBED shows: an episode retention deleted locally (or
            // one that finished and fell out of the window) leaves the device too, so the iPod
            // tracks the subscription window instead of accreting forever.
            var deviceSource = $"device:{dev.MountPath}";
            var subscribedShows = new HashSet<string>(
                subs.Values.Select(s => s.Title).Where(t => !string.IsNullOrEmpty(t))!,
                StringComparer.OrdinalIgnoreCase);
            var stale = _allItems.Where(i => i.Source == deviceSource
                                             && i.Kind == MediaKind.Podcast
                                             && i.Album is { } show && subscribedShows.Contains(show)
                                             && !localKeys.Contains($"{show}\n{i.Title}"))
                                 .ToList();
            foreach (var staleEp in stale)
            {
                try
                {
                    SetLcdBusy($"Removing “{staleEp.Title}”…");
                    await ipod.RemoveTrackAsync(staleEp);
                    _allItems.Remove(staleEp);
                    pruned++;
                    _log.Information("Pruned stale device episode {Show} / {Title}", staleEp.Album, staleEp.Title);
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Couldn't prune device episode {Title}", staleEp.Title);
                }
            }
            if (pruned > 0)
            {
                ApplyFilter();
            }

            if (episodes.Count == 0 && pruned == 0)
            {
                UpdateMainStatus("No downloaded podcasts to sync.");
                return;
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Podcast sync to {Device} failed", dev.MountPath);
            UpdateMainStatus($"Podcast sync failed: {ex.Message}");
            return;
        }
        finally
        {
            EndLcdBusy();
        }

        // The batch podcast write only touched the on-device database - unlike the music/playlist
        // sync it built no device MediaItems, so re-read the library to surface the new episodes in
        // the iPod's Podcasts view without waiting for a reconnect.
        if (added > 0)
        {
            await ReloadStockIPodLibraryAsync(dev);
        }

        _log.Information("Synced podcasts to {Device}: added={Added} pruned={Pruned}", dev.MountPath, added, pruned);
        UpdateMainStatus((added, pruned) switch
        {
            (> 0, > 0) => $"Synced {Count(added, "episode")} to {dev.Name}, removed {Count(pruned, "stale one")}.",
            (> 0, _)   => $"Synced {Count(added, "episode")} to {dev.Name}.",
            (_, > 0)   => $"Removed {Count(pruned, "stale episode")} from {dev.Name}.",
            _          => "Podcasts are already in sync.",
        });
    }

    /// <summary>
    /// Re-reads a stock iPod's on-device library and swaps the result into <see cref="_allItems"/>,
    /// refreshing the capacity split and the active view. The music/playlist sync updates items in
    /// place, but the batch podcast sync writes only the database, so it calls this to surface the
    /// freshly-added episodes without a reconnect. No-op for non-stock devices.
    /// </summary>
    private async Task ReloadStockIPodLibraryAsync(ConnectedDevice device)
    {
        if (device.DeviceType != DeviceType.StockIPod)
        {
            return;
        }

        var library = await IPodDevice.For(device).ReadLibraryAsync();
        PublishDevicePlaylists(device, library.Playlists);

        var source = $"device:{device.MountPath}";
        _allItems.RemoveAll(i => i.Source == source);
        _allItems.AddRange(library.Tracks);

        device.SetSpaceFrom(library.Tracks);

        ApplyFilter();
    }

    /// <summary>The devices whose sidebar row the user closed. Rows are open by default, so only closed ones are stored.</summary>
    private const string CollapsedDevicesKey = "OrgZ.Devices.Collapsed";

    private static List<string> SavedCollapsedDevices() =>
        Settings.Get<List<string>>(CollapsedDevicesKey, []) ?? [];

    private static void SaveCollapsedDevices(IEnumerable<string> keys)
    {
        Settings.Set(CollapsedDevicesKey, keys.ToList());
        Settings.SaveDeferred();
    }

    /// <summary>What a device's open/closed state is remembered under: the iPod's own identity where it has
    /// one, so the state follows the iPod to another drive letter, else its name.</summary>
    internal static string DeviceCollapseKey(ConnectedDevice device)
        => !string.IsNullOrWhiteSpace(device.FireWireGuid) ? device.FireWireGuid!
         : !string.IsNullOrWhiteSpace(device.Serial) ? device.Serial!
         : !string.IsNullOrWhiteSpace(device.Name) ? device.Name : device.MountPath;

    /// <summary>The closed-device list after the device under <paramref name="key"/> is opened or closed.</summary>
    internal static List<string> WithDeviceExpanded(IEnumerable<string> collapsed, string key, bool expanded)
    {
        var set = new SortedSet<string>(collapsed.Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.OrdinalIgnoreCase);
        if (expanded)
        {
            set.Remove(key);
        }
        else
        {
            set.Add(key);
        }
        return set.ToList();
    }

    private async Task HandleDeviceConnectedAsync(ConnectedDevice device)
    {
        if (_connectedDevices.TryGetValue(device.MountPath, out var existing))
        {
            // Same physical device re-announced (a duplicate arrival event) - ignore.
            if (DeviceDetectionService.IsSameConnectedDevice(existing, device))
            {
                _log.Debug("HandleDeviceConnectedAsync ignored — {MountPath} already connected (same device)", device.MountPath);
                return;
            }

            // A DIFFERENT iPod now occupies this mount - the previous one's removal was
            // missed/late. Tear it down (drops its tracks + sidebar entry) before the new one
            // connects, so the grid doesn't keep showing the old iPod's library at the reused
            // drive letter.
            _log.Information("HandleDeviceConnectedAsync: {MountPath} now holds a different device — replacing \"{Old}\" with \"{New}\"", device.MountPath, existing.Name, device.Name);
            HandleDeviceDisconnected(device.MountPath);
        }

        _connectedDevices[device.MountPath] = device;

        // Cancellation scope for this device's library scan. Disconnect (or a swap re-using the drive
        // letter) cancels it, which both aborts the read and voids every batch still queued on the
        // dispatcher - see FlushBatch below.
        var scanCts = new CancellationTokenSource();
        _deviceScanCts[device.MountPath] = scanCts;
        var scanToken = scanCts.Token;

        OnPropertyChanged(nameof(CanSyncToIPod));

        var viewKey = $"Device:{device.MountPath}";
        ListViewConfigs.Register(viewKey, ListViewConfigs.BuildDeviceConfig(device.MountPath, MenuInfoFor(device)));

        // The device row itself IS the music view (its ViewConfigKey = "Device:{mount}"). The
        // Podcasts / Audiobooks children are device-scoped sub-views, enabled per the model's
        // capability (via IPodDevice) - and skipped entirely for one-list devices (Shuffles), where
        // pushed episodes fold into the single track list and the sub-views could only ever be empty.
        var ipod = IPodDevice.For(device);
        device.HasKindSubViews = ipod.HasKindSubViews;

        var sidebarItem = new SidebarItem
        {
            Name = device.SidebarLabel,
            Icon = device.Icon,
            IconBitmap = device.GenerationImage,
            Category = "DEVICES",
            IsEnabled = true,
            ViewConfigKey = viewKey,
            IsUnreadableDevice = device.IsUnreadable,
            IsCollapsible = !device.IsUnreadable,
            IsExpanded = !SavedCollapsedDevices().Contains(DeviceCollapseKey(device), StringComparer.OrdinalIgnoreCase),
        };
        var collapseKey = DeviceCollapseKey(device);
        sidebarItem.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SidebarItem.IsExpanded))
            {
                SaveCollapsedDevices(WithDeviceExpanded(SavedCollapsedDevices(), collapseKey, sidebarItem.IsExpanded));
            }
        };

        if (device.IsUnreadable)
        {
            // Nothing to scan and nothing to read - the view shows the warning in place of tracks.
            DeviceItems.Add(sidebarItem);
            UpdateMainStatus($"{device.SidebarLabel} can't be read.");
            return;
        }

        if (ipod.HasKindSubViews)
        {
            ListViewConfigs.Register($"{viewKey}:{MediaKind.Podcast}", ListViewConfigs.BuildDeviceKindConfig(device.MountPath, MediaKind.Podcast, MenuInfoFor(device)));
            ListViewConfigs.Register($"{viewKey}:{MediaKind.Audiobook}", ListViewConfigs.BuildDeviceKindConfig(device.MountPath, MediaKind.Audiobook, MenuInfoFor(device)));

            sidebarItem.Children.Add(new SidebarItem
            {
                Name = "Podcasts",
                Icon = "fa-solid fa-podcast",
                Category = "DEVICE",
                IsEnabled = ipod.SupportsPodcasts,
                ViewConfigKey = $"{viewKey}:{MediaKind.Podcast}",
            });

            sidebarItem.Children.Add(new SidebarItem
            {
                Name = "Audiobooks",
                Icon = "fa-solid fa-headphones",
                Category = "DEVICE",
                IsEnabled = ipod.SupportsAudiobooks,
                ViewConfigKey = $"{viewKey}:{MediaKind.Audiobook}",
            });
        }

        DeviceItems.Add(sidebarItem);

        BeginLcdBusy($"Scanning {device.Name}");
        _log.Information("Device scan starting: MountPath={MountPath} Type={DeviceType} Name={Name}", device.MountPath, device.DeviceType, device.Name);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var beforeCount = _allItems.Count;

            // Stream scanned items into _allItems in small batches so the grid fills in as the scan runs,
            // instead of staying empty until it completes. Each batch is marshalled to the UI thread,
            // grows the capacity bar, and re-applies the filter when this device is the selected view.
            long audioBytes = 0;
            void FlushBatch(IReadOnlyList<MediaItem> batch)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    // The device left while this batch sat in the dispatcher queue - dropping it here is
                    // what keeps a departed iPod's rows from re-populating _allItems after teardown.
                    if (scanToken.IsCancellationRequested)
                    {
                        return;
                    }
                    _allItems.AddRange(batch);
                    // Approximate progressive fill while the scan streams; SetSpaceFrom below is the authority.
                    audioBytes += batch.Where(i => i.Kind != MediaKind.Podcast).Sum(i => i.FileSize ?? 0);
                    device.AudioSpace = audioBytes;
                    if (SelectedSidebarItem == sidebarItem)
                    {
                        ApplyFilter();
                    }
                });
            }

            // One polymorphic read path - the tier (SQLite .itlp, binary iTunesDB, or filesystem walk) is
            // chosen inside IPodDevice; playlists come back with the library rather than via a callback.
            var library = await IPodDevice.For(device).ReadLibraryAsync(FlushBatch, d => SetLcdBusy(d), scanToken);
            scanToken.ThrowIfCancellationRequested();   // disconnected between the last batch and completion
            PublishDevicePlaylists(device, library.Playlists);

            sw.Stop();
            var afterCount = _allItems.Count;
            device.SetSpaceFrom(library.Tracks);

            _log.Information("Device scan complete: MountPath={MountPath} Tracks={Tracks} ScanMs={ScanMs} _allItems {Before}->{After}", device.MountPath, library.Tracks.Count, sw.ElapsedMilliseconds, beforeCount, afterCount);

            if (SelectedSidebarItem == sidebarItem)
            {
                _log.Debug("Selected sidebar is the just-scanned device; re-applying filter");
                ApplyFilter();
            }
        }
        catch (OperationCanceledException) when (scanToken.IsCancellationRequested)
        {
            sw.Stop();
            _log.Information("Device scan cancelled: MountPath={MountPath} disconnected mid-scan after {ElapsedMs}ms", device.MountPath, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _log.Error(ex, "Device scan failed: MountPath={MountPath} ElapsedMs={ElapsedMs}", device.MountPath, sw.ElapsedMilliseconds);
        }
        finally
        {
            EndLcdBusy();
            // Only clear the registration if it's still OURS - a swap may already have installed the
            // replacement device's CTS under this mount path.
            if (_deviceScanCts.TryGetValue(device.MountPath, out var current) && ReferenceEquals(current, scanCts))
            {
                _deviceScanCts.Remove(device.MountPath);
            }
            scanCts.Dispose();
        }

        await MaybeAutoReadIdentityAsync(device);
    }

    // iPods whose privileged identity read we've already attempted this session, keyed by the
    // most stable id - so we prompt at most once per device even across folder-watcher rescans
    // or a quick unplug/replug, and never nag after the user declines.
    private readonly HashSet<string> _identityReadAttempted = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Automatic identity read on connect - but only when the privileged helper service is
    /// installed and can do it silently (no UAC / auth dialog). Without the service we do
    /// NOT auto-fire a prompt; the manual info-bar affordance stays as the (deliberately
    /// unlovely) fallback. So installing the service is what turns "click to read" into
    /// "it's just there", with no per-connect permission prompt on any OS.
    /// </summary>
    private async Task MaybeAutoReadIdentityAsync(ConnectedDevice device)
    {
        if (!device.NeedsPrivilegedIdentity)
        {
            return;
        }

        if (!await DeviceHelperClient.IsAvailableAsync())
        {
            return;
        }

        var key = device.FireWireGuid ?? device.Serial ?? device.MountPath;
        if (!_identityReadAttempted.Add(key))
        {
            return;
        }

        await ReadDeviceIdentityAsync(device);
    }

    /// <summary>
    /// Reads the privileged iPod identity - serial + Apple OS version - that only a raw
    /// disk read can recover (UAC on Windows, authopen on macOS), persisting anything new
    /// to <c>/.orgz/device</c>. Returns true if a field was learned. The single source for
    /// both the automatic read-on-connect and the manual info-bar retry.
    /// </summary>
    internal async Task<bool> ReadDeviceIdentityAsync(ConnectedDevice device)
    {
        if (device.DeviceType != DeviceType.StockIPod)
        {
            return false;
        }

        try
        {
            // Prefer the privileged helper service - it does the raw read as root/LocalSystem
            // with NO prompt. Only if it isn't installed do we fall back to the per-operation
            // elevation (UAC / authopen), which is what the manual click triggers.
            var viaService = await DeviceHelperClient.ReadIdentityAsync(device.MountPath, device.IpodGeneration);
            if (viaService is { } svc && ApplyIdentity(device, svc.Serial, svc.FirmwareVersion, svc.ModelNumber))
            {
                _log.Information("Read iPod identity via helper service for {MountPath}: Version={Version} Serial={Serial}", device.MountPath, device.AppleFirmwareVersion, device.Serial);
                return true;
            }

            var learned = false;
            if (OperatingSystem.IsMacOS())
            {
                var mac = await Task.Run(() => IPodFirmwarePartition.ReadIdentityMacOS(device.MountPath, device.IpodGeneration));
                _log.Debug("macOS firmware read diagnostic for {MountPath}:\n{Diagnostic}", device.MountPath, mac.Diagnostic);
                learned = ApplyIdentity(device, mac.Serial, mac.Version, mac.ModelNumber);
            }
            else if (OperatingSystem.IsWindows())
            {
                // Windows already has the serial from WMI; the elevated read fills the OS version.
                var result = await IPodFirmwareElevation.ReadAsync(device.MountPath, device.IpodGeneration);
                if (result.UserDeclined)
                {
                    _log.Information("User declined elevation for iPod identity read on {MountPath}", device.MountPath);
                }
                else if (string.IsNullOrWhiteSpace(result.Version))
                {
                    _log.Warning("iPod identity read returned no version for {MountPath}: {Diagnostic}", device.MountPath, result.Diagnostic);
                }
                learned = ApplyIdentity(device, serial: null, version: result.Version, modelNumber: null);
            }

            if (learned)
            {
                _log.Information("Read iPod identity for {MountPath}: Version={Version} Serial={Serial} ModelNumber={ModelNumber}", device.MountPath, device.AppleFirmwareVersion, device.Serial, device.AppleModelNumber);
            }
            return learned;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Device identity read failed for {MountPath}", device.MountPath);
            return false;
        }
    }

    /// <summary>
    /// Merges freshly-read identity fields into a live device (never overwriting a value we
    /// already have), decoding the model from a recovered serial, and persisting to
    /// <c>/.orgz/device</c> when anything changed. Shared by the service and fallback paths.
    /// </summary>
    private bool ApplyIdentity(ConnectedDevice device, string? serial, string? version, string? modelNumber)
    {
        var learned = false;
        var gotExactModel = false;
        if (!string.IsNullOrWhiteSpace(serial) && string.IsNullOrWhiteSpace(device.Serial))
        {
            device.Serial = serial;
            learned = true;
            if (IPodModelDatabase.LookupBySerial(serial) is { } info)
            {
                device.Model = info.DisplayNameForActualCapacity(device.TotalSpace);
                device.IpodGeneration = info.Generation;
                device.Color = info.Color;
                device.IsGenerationProvisional = false;
                gotExactModel = true;
            }
        }
        if (!string.IsNullOrWhiteSpace(modelNumber) && string.IsNullOrWhiteSpace(device.AppleModelNumber))
        {
            device.AppleModelNumber = modelNumber;
            learned = true;
            // The model number decodes to the exact model/colour/capacity too - use it when the
            // serial didn't already give us one (or its suffix wasn't in the table).
            if (!gotExactModel && IPodModelDatabase.LookupByModelNumber(modelNumber) is { } minfo)
            {
                device.Model = minfo.DisplayNameForActualCapacity(device.TotalSpace);
                device.IpodGeneration = minfo.Generation;
                device.Color = minfo.Color;
                device.IsGenerationProvisional = false;
            }
        }
        if (!string.IsNullOrWhiteSpace(version) && string.IsNullOrWhiteSpace(device.AppleFirmwareVersion))
        {
            device.AppleFirmwareVersion = version;
            learned = true;
        }

        if (learned)
        {
            DeviceFingerprint.PersistDeviceRecord(device);
        }
        return learned;
    }

    /// <summary>
    /// Re-runs device fingerprinting for the selected device without requiring a
    /// reconnect. Useful after the user has edited /.orgz/device or wants to pick up
    /// new metadata from a freshly-booted firmware mode.
    /// </summary>
    /// <summary>
    /// A device was renamed outside OrgZ while plugged in. The new label is what the user typed, so
    /// it becomes the device's name. On a stock iPod the name also lives in DeviceInfo and the
    /// iTunesDB (which win over the label on the next plug-in), so it is written there too - the
    /// same places an in-app rename writes. A label that only restates the current name (FAT32
    /// stores labels uppercased and clipped to 11 characters, and OrgZ's own rename sets the label
    /// as well) is not a rename and changes nothing.
    /// </summary>
    internal async Task HandleDeviceLabelChangedAsync(string mountPath, string label)
    {
        if (!_connectedDevices.TryGetValue(mountPath, out var dev))
        {
            return;
        }

        if (IsSameNameAsLabel(dev.Name, label))
        {
            return;
        }

        var item = DeviceItems.FirstOrDefault(d => d.ViewConfigKey == $"Device:{mountPath}");
        try
        {
            if (dev.DeviceType == DeviceType.StockIPod)
            {
                await DeviceWriteGate.RunAsync(dev.MountPath, () =>
                {
                    IPodRename.WriteName(dev.MountPath, label);
                    IPodTrackImporter.RenameMasterPlaylist(dev.MountPath, dev.IpodGeneration, dev.FireWireGuid, label);
                    return Task.CompletedTask;
                });
            }

            _log.Information("Device {Mount} renamed outside OrgZ to {Name}", mountPath, label);
            if (item is not null)
            {
                RefreshDeviceInfo(item);
            }
            UpdateMainStatus($"{dev.Name} was renamed.");
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not follow the rename of {Mount}", mountPath);
        }
    }

    /// <summary>True when a volume label is just the device name as FAT32 stores it: compared
    /// case-insensitively, and against the name clipped to the 11 characters a label can hold.</summary>
    internal static bool IsSameNameAsLabel(string? name, string label)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        var clipped = name.Length > 11 ? name[..11] : name;
        return string.Equals(name.Trim(), label.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(clipped.Trim(), label.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    internal void RefreshDeviceInfo(SidebarItem item)
    {
        if (item.ViewConfigKey?.StartsWith("Device:") != true)
        {
            return;
        }

        var mountPath = item.ViewConfigKey["Device:".Length..];
        if (!_connectedDevices.TryGetValue(mountPath, out var oldDevice))
        {
            return;
        }

        try
        {
            var drive = new DriveInfo(mountPath);
            var refreshed = DeviceFingerprint.Identify(drive);
            if (refreshed != null)
            {
                // Copy the fresh values back into the live device so existing bindings update
                oldDevice.Name                 = refreshed.Name;
                oldDevice.Model                = refreshed.Model;
                oldDevice.HardwareModel        = refreshed.HardwareModel;
                oldDevice.Serial               = refreshed.Serial;
                oldDevice.FireWireGuid         = refreshed.FireWireGuid;
                oldDevice.AppleModelNumber     = refreshed.AppleModelNumber;
                oldDevice.IpodGeneration       = refreshed.IpodGeneration;
                oldDevice.FirmwareVersion      = refreshed.FirmwareVersion;
                oldDevice.AppleFirmwareVersion = refreshed.AppleFirmwareVersion;
                oldDevice.Format               = refreshed.Format;
                oldDevice.RefreshSpace();

                // The sidebar row's label is a snapshot from connect time - push the fresh one
                // (renames land here via RenameDeviceAsync -> RefreshDeviceInfo).
                item.Name = oldDevice.SidebarLabel;

                DeviceFingerprint.PersistDeviceRecord(oldDevice);
                _log.Information("Refreshed device info: {Model} at {MountPath}", oldDevice.Model, mountPath);
            }
            else
            {
                _log.Warning("Refresh: device at {MountPath} no longer recognized", mountPath);
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Refresh failed for {MountPath}", mountPath);
        }
    }

    internal void EjectDevice(SidebarItem item)
    {
        if (item.ViewConfigKey?.StartsWith("Device:") != true)
        {
            return;
        }
        EjectByMount(item.ViewConfigKey["Device:".Length..], item.Name);
    }

    /// <summary>Ejects the device currently shown in the view - the iPod-view header button.</summary>
    [RelayCommand]
    private void EjectSelectedDevice()
    {
        if (SelectedDevice is { } dev)
        {
            EjectByMount(dev.MountPath, dev.Name);
        }
    }

    /// <summary>
    /// Erases a connected iPod: deletes all music/artwork and empties its library (via
    /// <see cref="IPodDevice.EraseAsync"/>), then ejects so the wipe flushes to the removable drive
    /// - reconnecting shows a clean, empty iPod ready to load. For second-hand iPods. Invoked from
    /// the device right-click menu (Settings > Erase, which names the player).
    /// </summary>
    internal async Task EraseDeviceAsync(SidebarItem? item)
    {
        var dev = DeviceForSidebarItem(item);
        if (dev is null)
        {
            return;
        }

        var ipod = IPodDevice.For(dev);
        bool restore = ipod is ShuffleIPod && ShuffleRestore.IsSupported;

        var confirm = new Views.ConfirmDialog(
            $"Erase {dev.ProductName}",
            restore
                ? $"Erase EVERYTHING on “{dev.Name}”?\n\nThis reformats the drive the way a restore does and sets it up empty. It cannot be undone."
                : $"Erase EVERYTHING on “{dev.Name}”?\n\nThis permanently deletes all music, playlists, and artwork on the device, leaving it empty. It cannot be undone.",
            "Erase");
        if (!await confirm.ShowDialog<bool>(_window))
        {
            return;
        }

        if (restore)
        {
            await RestoreShuffleAsync(dev);
            return;
        }

        using var volumeHold = DeviceVolumeHold.During(dev.MountPath);
        BeginLcdBusy($"Erasing {dev.Name}");
        int removed = 0;
        try
        {
            removed = await ipod.EraseAsync();

            // Privacy pass: an erased iPod stops testifying. The iTunesPrefs machine-name slots
            // become "{user}'s Computer", and OrgZ's own .orgzbak ghosts (pre-erase databases with
            // their track lists and old device name) go with them.
            if (dev.DeviceType == DeviceType.StockIPod)
            {
                await Task.Run(() =>
                {
                    IPodHostPrefs.ScrubHosts(dev.MountPath);
                    IPodHostPrefs.PurgeBackups(dev.MountPath);
                });
                var hosts = IPodHostPrefs.ReadHosts(dev.MountPath);
                dev.HostUserName = hosts.UserName;
                dev.HostComputer = hosts.Computer;
                dev.SetHostRecords(hosts.LegacySlots.Select(s => s.Value).ToList(), hosts.Computer);
            }
        }
        catch (NotImplementedException)
        {
            UpdateMainStatus($"Erase isn't supported on {dev.Name} yet.");
            return;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Erase failed for {Device}", dev.MountPath);
            UpdateMainStatus($"Erase failed: {ex.Message}");
            return;
        }
        finally
        {
            EndLcdBusy();
        }

        _log.Information("Erased {Device}: removed {Count} file(s)", dev.MountPath, removed);

        // Refresh IN PLACE - drop the erased device's now-stale items, clear its playlists, and zero
        // its audio usage so the view + capacity bar show the empty library immediately. Critically
        // we do NOT pull the device off the sidebar (the old teardown+re-add read as an eject). The
        // iPod stays mounted and selected. (FAT32 quick-removal flushes the wipe on close.)
        _allItems.RemoveAll(i => i.Source == $"device:{dev.MountPath}");
        PublishDevicePlaylists(dev, Array.Empty<DevicePlaylist>());
        dev.SetSpaceFrom([]);
        ApplyFilter();
        UpdateMainStatus($"Erased {dev.Name} — {removed} file(s) removed. The library is now empty.");
    }

    /// <summary>
    /// Erase for an iPod Shuffle: reformat the drive exactly as the Shuffle formats itself on a restore, then
    /// set it up empty and owned by this library. Deleting files alone would keep whatever format the drive
    /// had, and the Shuffle's firmware won't play from every one.
    /// </summary>
    private async Task RestoreShuffleAsync(ConnectedDevice dev)
    {
        var mount = dev.MountPath;
        BeginLcdBusy($"Restoring {dev.Name}");
        try
        {
            // Nothing of ours may stay open on the drive, or Windows won't let it be locked for formatting.
            if (_deviceScanCts.Remove(mount, out var scanCts))
            {
                scanCts.Cancel();
            }
            ReleaseDeviceHandles(mount);
            DeviceVolumeHold.Release(mount);

            var label = IPodRename.SanitizeVolumeLabel(dev.Name ?? "");
            if (label.Length == 0)
            {
                label = "IPOD";
            }

            SetLcdBusy("Formatting", 0.2);
            await Task.Run(() => ShuffleRestore.Format(mount, label));

            SetLcdBusy("Waiting for the drive", 0.5);
            if (!await ShuffleRestore.WaitForMountAsync(mount, TimeSpan.FromSeconds(20)))
            {
                UpdateMainStatus($"{dev.Name} was formatted but didn't come back. Unplug it and plug it in again to finish setting it up.");
                return;
            }

            SetLcdBusy("Setting up", 0.8);
            bool setUp = await Task.Run(() => IPodSetup.PrepareIfNeeded(dev));

            _log.Information("Restored {Device} at {Mount} (set up: {SetUp})", dev.Name, mount, setUp);
            _allItems.RemoveAll(i => i.Source == $"device:{mount}");
            PublishDevicePlaylists(dev, Array.Empty<DevicePlaylist>());
            dev.SetSpaceFrom([]);
            ApplyFilter();
            _deviceDetection?.Reidentify(mount);
            UpdateMainStatus(setUp
                ? $"Restored {dev.Name}. It is empty and ready to sync."
                : $"Formatted {dev.Name}, but setting it up failed - see the log.");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Restore failed for {Device}", mount);
            UpdateMainStatus($"Restore failed: {ex.Message}");
        }
        finally
        {
            EndLcdBusy();
        }
    }

    private void EjectByMount(string mountPath, string? name)
    {
        // Let go of everything we hold on the device first, or Windows can't eject it.
        ReleaseDeviceHandles(mountPath);

        if (DeviceEjector.Eject(mountPath, out var error))
        {
            _log.Information("Ejected {Name} at {MountPath}", name, mountPath);
            UpdateMainStatus($"Ejected {name}.");
            // The WMI removal event will fire shortly and HandleDeviceDisconnected will
            // tear down the sidebar entry, view config, and items.
        }
        else
        {
            _log.Warning("Eject failed for {Name} at {MountPath}: {Error}", name, mountPath, error ?? "unknown error");
            UpdateMainStatus($"Couldn't eject {name} — {error ?? "it may still be in use"}.");
        }
    }

    /// <summary>
    /// Releases everything OrgZ holds on a device so the OS can eject it cleanly: stops playback when
    /// the current track lives on it (which frees the backing file handle), drops pooled SQLite
    /// connections (the device's <c>/.orgz/library.db</c>), and clears the cached ArtworkDB reader.
    /// </summary>
    private void ReleaseDeviceHandles(string mountPath)
    {
        if (CurrentPlayingItem?.Source == $"device:{mountPath}")
        {
            _log.Information("Stopping playback from {MountPath} ahead of eject", mountPath);
            ClearPlayback();
        }

        // The /.orgz cache uses pooled per-op connections; clear the pool so its handle releases.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        IPodArtworkReader.Invalidate(mountPath);
    }

    private void HandleDeviceDisconnected(string mountPath)
    {
        if (!_connectedDevices.Remove(mountPath))
        {
            return;
        }

        // Cancel the in-flight library scan first, so batches it already queued on the dispatcher void
        // themselves (FlushBatch checks the token) instead of re-populating _allItems after the
        // RemoveAll below.
        if (_deviceScanCts.Remove(mountPath, out var scanCts))
        {
            scanCts.Cancel();
        }

        // Release the mount-path-keyed handles (pooled SQLite connections + the cached ArtworkDB reader)
        // and stop playback from this device. Without this, a DIFFERENT iPod arriving on the same reused
        // drive letter would reuse the departed iPod's pooled DB handle + artwork cache and show its
        // library - the eject path already did this, but WMI-removal and hot-swap disconnects did not.
        ReleaseDeviceHandles(mountPath);

        OnPropertyChanged(nameof(CanSyncToIPod));

        var source = $"device:{mountPath}";
        var viewKey = $"Device:{mountPath}";

        _allItems.RemoveAll(i => i.Source == source);

        // Evict every cached view that can still show the departed iPod's rows. The device's own view
        // family must go: a different iPod arriving at the reused drive letter inherits the exact same
        // view key, and with _dataVersion untouched by any of the removals above, ApplyFilter's reuse
        // path would serve the OLD iPod's cached list verbatim - the swapped-in device showing its
        // predecessor's library. The content scan catches device rows cached under non-device keys
        // (a favorited device track sitting in the Favorites view's cache).
        var evicted = _viewCache.Keys.Where(k => IsDeviceViewKeyFor(k, mountPath) || _viewCache[k].Items.Any(i => i.Source == source)).ToList();
        foreach (var key in evicted)
        {
            _viewCache.Remove(key);
        }

        // The device entry is a tree parent - removing it drops the Music/Podcasts/Audiobooks/playlist
        // children along with it, since they're just Children of the parent SidebarItem.
        var sidebarItem = DeviceItems.FirstOrDefault(d => d.ViewConfigKey == viewKey);
        if (sidebarItem != null)
        {
            DeviceItems.Remove(sidebarItem);
        }

        // The whole view-config family: the root view plus the Podcast/Audiobook/per-playlist sub-views
        // (removing only the root leaked the rest on every swap).
        ListViewConfigs.RemoveWithSubViews(viewKey);

        // If the user was viewing any part of this device tree - including a Podcasts/Audiobooks/playlist
        // child - fall back to the library. Otherwise, if the on-screen view's cache was evicted above,
        // it is showing rows the device took with it: rebuild it in place (fromViewSwitch keeps
        // _dataVersion untouched so unaffected views keep their cached state).
        if (IsDeviceViewKeyFor(SelectedSidebarItem?.ViewConfigKey, mountPath))
        {
            SelectedSidebarItem = LibraryItems.FirstOrDefault() ?? null;
        }
        else if (_activeViewConfig != null && evicted.Contains(_activeViewConfig.Key))
        {
            ApplyFilter(fromViewSwitch: true);
        }
    }

    /// <summary>
    /// Marshals a batch of device-side playlists back to the UI thread, replaces the
    /// device's current playlist list, and rebuilds the sidebar tree children under the
    /// "Playlists" node. Also registers/unregisters the per-playlist view configs so
    /// selecting a playlist in the sidebar filters the grid correctly.
    /// </summary>
    /// <summary>Playlist lists waiting to be shown, per device. A sync writes one playlist at a time and
    /// publishes after each; only the newest list matters by the time the UI gets to it.</summary>
    private readonly Helpers.LatestOnlyQueue<IReadOnlyList<DevicePlaylist>> _pendingDevicePlaylists = new();

    /// <summary>The device's playlists as last published - including one still waiting to be shown - so a
    /// change made on top of them doesn't lose the ones published just before it.</summary>
    internal IReadOnlyList<DevicePlaylist> LatestDevicePlaylists(ConnectedDevice device)
    {
        return _pendingDevicePlaylists.TryPeek(device.MountPath, out var pending) ? pending : device.Playlists.ToList();
    }

    /// <summary>
    /// Shows a device's playlists under it in the sidebar. Calls that arrive before the UI has shown the last
    /// one merge into a single update with the newest list: a sync of 85 playlists used to queue 85 rebuilds
    /// of all 85 rows, and the window froze for half a minute laying them out.
    /// </summary>
    private void PublishDevicePlaylists(ConnectedDevice device, IReadOnlyList<DevicePlaylist> playlists)
    {
        if (!_pendingDevicePlaylists.Offer(device.MountPath, playlists))
        {
            return;   // the update already queued will show this newer list
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_pendingDevicePlaylists.TryTake(device.MountPath, out var latest))
            {
                ApplyDevicePlaylists(device, latest);
            }
        });
    }

    private void ApplyDevicePlaylists(ConnectedDevice device, IReadOnlyList<DevicePlaylist> playlists)
    {
        var mountPath = device.MountPath;

        // Swap the device's playlist collection atomically - callers can bind to it
        // if we ever want a device-level playlist header.
        device.Playlists.Clear();
        foreach (var pl in playlists)
        {
            device.Playlists.Add(pl);
        }

        // Playlists hang directly off the device node (no "Playlists" grouping node).
        // If the user disconnected between scan completion and this dispatch, the device
        // item won't be there - just bail.
        var deviceViewKey = $"Device:{mountPath}";
        var deviceParent = DeviceItems.FirstOrDefault(d => d.ViewConfigKey == deviceViewKey);
        if (deviceParent == null)
        {
            return;
        }

        // Each playlist's track list may have changed even when its name hasn't, so its view is always refreshed.
        var playlistPrefix = $"Device:{mountPath}:Playlist:";
        var wanted = playlists.Select(pl => (Key: playlistPrefix + pl.Key, pl.Name)).ToList();
        foreach (var pl in playlists)
        {
            var viewKey = playlistPrefix + pl.Key;
            ListViewConfigs.Register(viewKey, ListViewConfigs.BuildDevicePlaylistConfig(viewKey, pl.TrackIds, MenuInfoFor(device)));
        }

        // The rows only change when the list of playlists does. Rebuilding identical rows is what made
        // a sync's end freeze the window - and it would also drop a selected playlist's row from under it.
        var shown = deviceParent.Children.Where(c => c.ViewConfigKey?.StartsWith(playlistPrefix, StringComparison.Ordinal) == true).ToList();
        if (shown.Select(c => (Key: c.ViewConfigKey!, c.Name)).SequenceEqual(wanted))
        {
            return;
        }

        // Drop previously-published playlist rows (+ the views of playlists that are gone). Identified by the
        // per-playlist view-key prefix, so the Podcasts / Audiobooks placeholders are left in place.
        var wantedKeys = wanted.Select(w => w.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in shown)
        {
            if (stale.ViewConfigKey != null && !wantedKeys.Contains(stale.ViewConfigKey))
            {
                ListViewConfigs.Remove(stale.ViewConfigKey);
            }
            deviceParent.Children.Remove(stale);
        }

        // Append the playlists below the Podcasts / Audiobooks nodes - same level, not nested.
        foreach (var (viewKey, name) in wanted)
        {
            deviceParent.Children.Add(new SidebarItem
            {
                Name = name,
                Icon = "fa-solid fa-list-ul",
                Category = "DEVICE",
                IsEnabled = true,
                ViewConfigKey = viewKey,
            });
        }

        _log.Information("Device playlists published: MountPath={MountPath} Count={Count}", mountPath, playlists.Count);
    }
}
