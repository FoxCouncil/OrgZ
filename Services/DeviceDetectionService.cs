// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Serilog;

#if WINDOWS
using System.Management;
#endif

namespace OrgZ.Services;

/// <summary>
/// Event-driven detection of portable audio devices (iPods, Rockbox players).
/// Uses WMI's Win32_VolumeChangeEvent on Windows - no polling, no window hooks.
/// </summary>
public sealed class DeviceDetectionService : IDisposable
{
    private static readonly ILogger _log = Logging.For<DeviceDetectionService>();

    public event Action<ConnectedDevice>? DeviceConnected;
    public event Action<string>? DeviceDisconnected;

    /// <summary>Fires (after <see cref="DeviceDisconnected"/>) when the vanished volume's iPod is
    /// still on the USB bus in eject-limbo - iTunes/AMDS ejected it, the firmware took its storage
    /// offline, and only a physical replug revives it. The user deserves to be TOLD that, not a
    /// silently emptied sidebar. Carries the departed device's display name.
    ///
    /// WINDOWS-ONLY in practice: the limbo state is detected through the Windows USB node, so the
    /// only raise site is inside an #if WINDOWS block. The event itself is NOT compiled out,
    /// because the subscriber in the view model is shared across platforms - the pragma silences
    /// the "never used" warning the macOS and Linux legs would otherwise fail the zero-warning
    /// bar with, without splitting one handler into three.</summary>
#pragma warning disable CS0067
    public event Action<string>? DeviceEjectedByHost;
#pragma warning restore CS0067

    /// <summary>
    /// Fires when a CD-ROM drive sees media arrival or removal. The subscriber is expected
    /// to run its own TOC/MusicBrainz scan - this service only signals "something changed".
    /// </summary>
    public event Action? CdDriveEvent;

    /// <summary>
    /// A connected device's volume label changed (mount path, new label) - renamed in Explorer or
    /// by iTunes while plugged in. Windows raises no volume event for a label change, so labels are
    /// re-read on the poll below and compared with the last one seen.
    /// </summary>
    public event Action<string, string>? DeviceLabelChanged;

    private readonly Dictionary<string, string> _labels = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether each connected iPod had an <c>iPod_Control</c> folder when last looked at. An iTunes
    /// restore reformats the volume in place - the drive never unmounts, so no removal event fires - and the
    /// folder vanishing (or reappearing) is how that shows.</summary>
    private readonly Dictionary<string, bool> _hasControlFolder = new(StringComparer.OrdinalIgnoreCase);
    private int _labelCheckRunning;

    private readonly Dictionary<string, ConnectedDevice> _connected = new(StringComparer.OrdinalIgnoreCase);

#if WINDOWS
    private ManagementEventWatcher? _watcher;
#endif

    private readonly List<FileSystemWatcher> _linuxMountWatchers = [];

    /// <summary>
    /// Per-user roots that could not be watched at all yet because neither they nor their
    /// parent existed. Re-checked on the poll tick.
    /// </summary>
    private readonly List<string> _linuxPendingRoots = [];

    // CD media-arrival fallback poll. Win32_VolumeChangeEvent doesn't fire
    // reliably for audio-CD insertion on every USB CD drive - the optical
    // bridge swallows the event and we'd never know media is loaded. A 3s
    // tick that just signals CdDriveEvent lets ScanForCdAsync re-check via
    // IOCTL_STORAGE_CHECK_VERIFY (instant). The handler is idempotent and
    // skips when nothing changed, so this is cheap.
    private Avalonia.Threading.DispatcherTimer? _cdPollTimer;

    // Debounce: a flaky USB port can re-mount the same path multiple times per second.
    // Track the latest debounce generation per mount path - when the timer fires we only
    // act if the generation matches what we captured at scheduling time.
    private readonly Dictionary<string, int> _linuxMountDebounce = new(StringComparer.Ordinal);
    private readonly object _linuxMountDebounceLock = new();

    public IReadOnlyCollection<ConnectedDevice> Connected => _connected.Values;

    /// <summary>
    /// Enumerates currently-mounted devices and installs the platform hot-plug watcher.
    /// </summary>
    public void Start()
    {
        // Pick up devices that were already mounted at startup
        EnumerateExistingDrives();

        // Always-on CD fallback poll, cross-platform. Even when the WMI /
        // /Volumes / udisks2 watcher fires fine, the poll is a cheap safety
        // net; when it doesn't (USB CD bridges that drop the event) this is
        // the only thing that surfaces a freshly inserted disc.
        _cdPollTimer = new Avalonia.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3),
        };
        _cdPollTimer.Tick += (_, _) =>
        {
            CdDriveEvent?.Invoke();
            RetryPendingLinuxMountWatchers();
            CheckLabels();
        };
        _cdPollTimer.Start();

#if WINDOWS
        try
        {
            // EventType 2 = Arrival, 3 = Complete Removal
            var query = new WqlEventQuery("SELECT * FROM Win32_VolumeChangeEvent WHERE EventType = 2 OR EventType = 3");
            _watcher = new ManagementEventWatcher(query);
            _watcher.EventArrived += OnVolumeEvent;
            _watcher.Start();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "WMI watcher failed to start — device hot-plug detection disabled for this session");
        }
#else
        if (OperatingSystem.IsLinux())
        {
            StartLinuxMountWatchers();
        }
        else if (OperatingSystem.IsMacOS())
        {
            StartMacVolumeWatcher();
        }
#endif
    }

    // macOS auto-mounts removable media (USB sticks, audio CDs, disk images)
    // under /Volumes. Watching that directory for subdirectory creation/deletion
    // covers hot-plug events without depending on DiskArbitration callbacks -
    // good enough for the CD/iPod use cases without dragging in another runloop.
    private FileSystemWatcher? _macVolumeWatcher;

    private void StartMacVolumeWatcher()
    {
        const string Volumes = "/Volumes";
        if (!Directory.Exists(Volumes))
        {
            _log.Information("/Volumes missing — macOS hot-plug detection disabled for this session");
            return;
        }

        try
        {
            _macVolumeWatcher = new FileSystemWatcher(Volumes)
            {
                NotifyFilter = NotifyFilters.DirectoryName,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true,
            };
            _macVolumeWatcher.Created += OnMacVolumeCreated;
            _macVolumeWatcher.Deleted += OnMacVolumeDeleted;
            _log.Debug("macOS /Volumes watcher installed");
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Failed to install macOS /Volumes watcher — hot-plug detection disabled");
        }
    }

    private void OnMacVolumeCreated(object sender, FileSystemEventArgs e)
    {
        // cddafs synthesizes the .aiff files lazily; give the kernel a beat to
        // finish publishing the new volume before we ask DriveInfo about it. The DriveType
        // classification is volume I/O, so it stays on the continuation's pool thread -
        // only the CD event itself hops to the UI thread.
        _ = Task.Delay(TimeSpan.FromMilliseconds(600)).ContinueWith(_ =>
        {
            try
            {
                var drive = new DriveInfo(e.FullPath);
                if (drive.DriveType == DriveType.CDRom)
                {
                    // CDs route through ScanForCdAsync just like the startup scan.
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => CdDriveEvent?.Invoke());
                }
                else
                {
                    TryAddDrive(drive);
                }
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Volume {MountPath} not readable shortly after mount-create event", e.FullPath);
            }
        });
    }

    private void OnMacVolumeDeleted(object sender, FileSystemEventArgs e)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() => RemoveDrive(e.FullPath));
    }

    // udisks2 auto-mounts removable media under /media/$user on Debian/Ubuntu and
    // /run/media/$user on Fedora/Arch. Watching those directories for subdirectory
    // creation/deletion gives us hot-plug without polling /proc/self/mountinfo.
    //
    // Those per-user directories are created lazily, at the first mount - and /run is a tmpfs
    // recreated empty every boot - so on a machine that has not mounted removable media since
    // power-on neither exists when OrgZ starts. Watching only them meant hot-plug was dead for
    // the whole session in exactly the common case: boot, launch OrgZ, then plug the iPod in.
    // So fall back to the parent (which is where the per-user directory itself appears), and
    // when even that is missing, keep re-checking on the poll tick.
    private void StartLinuxMountWatchers()
    {
        var user = Environment.UserName;
        var roots = new[]
        {
            $"/media/{user}",
            $"/run/media/{user}",
        };

        foreach (var root in roots)
        {
            InstallLinuxMountWatcher(root);
        }

        if (_linuxMountWatchers.Count == 0 && _linuxPendingRoots.Count == 0)
        {
            _log.Information("No udisks2 mount root present — Linux hot-plug detection disabled for this session");
        }
    }

    /// <summary>
    /// Watches <paramref name="root"/> when it exists, otherwise its parent (recursively, so the
    /// per-user directory appearing and the mount inside it are both seen). Returns true when a
    /// watcher was installed; a root with no parent either is queued for a later retry.
    /// </summary>
    private bool InstallLinuxMountWatcher(string root)
    {
        var parent = Path.GetDirectoryName(root);
        var watched = Directory.Exists(root) ? root : Directory.Exists(parent) ? parent : null;

        if (watched is null)
        {
            if (!_linuxPendingRoots.Contains(root))
            {
                _linuxPendingRoots.Add(root);
            }
            return false;
        }

        // A parent watcher has to be recursive - the per-user directory it is waiting for does
        // not exist yet, so the mount inside it is two levels down. That recursion is also what
        // marks it as a parent watcher for the depth filter in IsLinuxMountPoint.
        var isParent = watched != root;

        try
        {
            // KNOWN COST, deliberately left as is for now: inotify has no recursive mode, so
            // .NET emulates IncludeSubdirectories by adding a watch per subdirectory. On a
            // parent watcher over /media that means every mounted volume's whole tree, which
            // on a device with many folders can run into the per-user watch limit and then
            // silently stop delivering events. Making it non-recursive requires the parent
            // watcher to install a real per-user watcher when {parent}/{user} appears, and
            // that path cannot be exercised anywhere in this project's test setup - so it
            // wants a Linux box with a removable drive, not a guess.
            var watcher = new FileSystemWatcher(watched)
            {
                NotifyFilter = NotifyFilters.DirectoryName,
                IncludeSubdirectories = isParent,
                EnableRaisingEvents = true,
            };
            watcher.Created += OnLinuxMountCreated;
            watcher.Deleted += OnLinuxMountDeleted;
            _linuxMountWatchers.Add(watcher);
            _log.Debug("Linux mount watcher installed at {Root}", watched);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Failed to install Linux mount watcher at {Root}", watched);
            return false;
        }
    }

    /// <summary>
    /// Re-tries the roots that had nothing to watch at startup. Runs on the existing poll tick,
    /// and only does anything on a machine where udisks2 has not created its directories yet.
    /// </summary>
    private void RetryPendingLinuxMountWatchers()
    {
        if (_linuxPendingRoots.Count == 0)
        {
            return;
        }

        var installed = false;

        for (var i = _linuxPendingRoots.Count - 1; i >= 0; i--)
        {
            var root = _linuxPendingRoots[i];
            if (!Directory.Exists(root) && !Directory.Exists(Path.GetDirectoryName(root)))
            {
                continue;
            }

            _linuxPendingRoots.RemoveAt(i);
            installed |= InstallLinuxMountWatcher(root);
        }

        if (installed)
        {
            // The mount that created the directory is precisely the one the new watcher was too
            // late to see - sweep for it now. Registration de-duplicates by mount path.
            EnumerateExistingDrives();
        }
    }

    /// <summary>
    /// Whether a create/delete event is a mounted volume rather than the per-user directory
    /// itself (or something deeper inside a volume). Only applies to parent watchers - the
    /// recursive ones: udisks2 mounts at {parent}/{user}/{label}, so a volume is exactly two
    /// levels below the watched parent. Per-user watchers see only mounts and need no filter.
    /// </summary>
    private static bool IsLinuxMountPoint(object sender, string fullPath)
    {
        if (sender is not FileSystemWatcher watcher || !watcher.IncludeSubdirectories)
        {
            return true;
        }

        var userDirectory = Path.GetDirectoryName(fullPath);
        return userDirectory is not null && string.Equals(Path.GetDirectoryName(userDirectory), watcher.Path, StringComparison.Ordinal);
    }

    private void OnLinuxMountCreated(object sender, FileSystemEventArgs e) => Helpers.TaskObserver.Run(() => OnLinuxMountCreatedAsync(sender, e), nameof(OnLinuxMountCreated));

    private async Task OnLinuxMountCreatedAsync(object sender, FileSystemEventArgs e)
    {
        if (!IsLinuxMountPoint(sender, e.FullPath))
        {
            return;
        }

        // Debounce: if the same mount path fires multiple Created events within the
        // delay window (flaky USB port, udisks2 retry logic, Finder probe), only the
        // latest one wins. Each event bumps the generation counter; the timer checks
        // at dispatch time that its captured generation still matches current.
        int myGeneration;
        lock (_linuxMountDebounceLock)
        {
            _linuxMountDebounce.TryGetValue(e.FullPath, out var current);
            myGeneration = current + 1;
            _linuxMountDebounce[e.FullPath] = myGeneration;
        }

        // Give udisks2 a beat to finish mounting the filesystem before we try to read it
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(600));
        }
        catch
        {
            // Delay doesn't throw in practice; defensive only
            return;
        }

        lock (_linuxMountDebounceLock)
        {
            if (!_linuxMountDebounce.TryGetValue(e.FullPath, out var current) || current != myGeneration)
            {
                // Superseded by a newer Created event - drop this one
                return;
            }
        }

        // Already off the UI thread (await continuation); TryAddDrive fingerprints on the
        // pool and hops to the UI thread only to register.
        try
        {
            TryAddDrive(new DriveInfo(e.FullPath));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Drive {MountPath} not readable 600ms after mount-create event", e.FullPath);
        }
    }

    private void OnLinuxMountDeleted(object sender, FileSystemEventArgs e)
    {
        if (!IsLinuxMountPoint(sender, e.FullPath))
        {
            return;
        }

        // Any pending debounce for this path is now moot - the mount is gone
        lock (_linuxMountDebounceLock)
        {
            _linuxMountDebounce.Remove(e.FullPath);
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() => RemoveDrive(e.FullPath));
    }

    private void EnumerateExistingDrives()
    {
        // Every step here does volume I/O - DriveType, fingerprint reads - and a wedged
        // drive (an optical mid-write, a dead network mount) blocks those calls for
        // MINUTES. The startup scan therefore runs entirely on the pool: enumerate and
        // fingerprint off-thread, then hop to the UI thread only to register each found
        // device, so handlers keep their thread expectations. Seen live: a mid-write
        // optical froze the whole app 7 s after launch when this ran on the UI thread.
        _ = Task.Run(() =>
        {
            bool sawCdDrive = false;

            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType == DriveType.CDRom)
                    {
                        sawCdDrive = true;
                        continue;
                    }

                    var device = DeviceFingerprint.Identify(drive);
                    if (device == null)
                    {
                        _log.Verbose("Drive {DriveName} did not fingerprint as a known device", drive.Name);
                        continue;
                    }

                    Avalonia.Threading.Dispatcher.UIThread.Post(() => RegisterIdentifiedDevice(device));
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Skipping unreadable drive {DriveName} during startup enumeration", drive.Name);
                }
            }

            // DriveInfo doesn't expose Linux optical drives (they're block devices,
            // not mount points), so consult the CD service directly there.
            if (!sawCdDrive && OperatingSystem.IsLinux() && CdAudioService.GetAllCdDrives().Count > 0)
            {
                sawCdDrive = true;
            }

            // Trigger one CD scan at startup if the machine has any CD drives.
            // The scan itself figures out which drives actually contain audio media.
            if (sawCdDrive)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => CdDriveEvent?.Invoke());
            }
        });
    }

    /// <summary>
    /// Fingerprints a drive on the thread pool, then registers it on the UI thread. Identify
    /// does volume I/O, WMI queries, and (elevated) SCSI reads with multi-second timeouts - an
    /// iFlash bridge can hold it for 30s - so it may never run on the UI thread. The startup
    /// scan learned that live (see <see cref="EnumerateExistingDrives"/>); the hot-plug paths
    /// carried the same freeze until they were routed through here. Safe to call from any thread.
    /// </summary>
    private void TryAddDrive(DriveInfo drive)
    {
        _ = Task.Run(() =>
        {
            try
            {
                var device = DeviceFingerprint.Identify(drive);
                if (device == null)
                {
                    _log.Verbose("Drive {DriveName} did not fingerprint as a known device", drive.Name);
                    return;
                }

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    // The user can yank a device faster than Identify returns - a late
                    // registration would resurrect a phantom the removal event already cleared.
                    if (!Directory.Exists(device.MountPath))
                    {
                        _log.Information("Device at {MountPath} vanished while being identified — not registering", device.MountPath);
                        return;
                    }

                    RegisterIdentifiedDevice(device);
                });
            }
            catch (Exception ex)
            {
                _log.Error(ex, "TryAddDrive failed for {DriveName}", drive.Name);
            }
        });
    }

    /// <summary>
    /// Registers a freshly-fingerprinted device and raises <see cref="DeviceConnected"/>.
    /// If the mount path is already occupied by a <em>different</em> physical device
    /// (per <see cref="IsSameConnectedDevice"/>), the previous one is disconnected first -
    /// its OS removal event was missed or arrived late (a fast iPod hot-swap, or an iPod
    /// re-enumerating at the same drive letter). Without this a second iPod plugged into a
    /// reused drive letter is dropped as a "duplicate arrival" and the app keeps showing the
    /// first device's library. Internal so the swap/dedup path is unit-testable without real
    /// hardware fingerprinting.
    /// </summary>
    internal void RegisterIdentifiedDevice(ConnectedDevice device)
    {
        if (_connected.TryGetValue(device.MountPath, out var existing))
        {
            if (IsSameConnectedDevice(existing, device))
            {
                _log.Verbose("Drive {MountPath} already connected (same device) — ignoring duplicate arrival", device.MountPath);
                return;
            }

            _log.Information("Drive {MountPath} now holds a different device — hot-swap (was Serial={OldSerial} GUID={OldGuid}, now Serial={NewSerial} GUID={NewGuid})",
                device.MountPath, existing.Serial, existing.FireWireGuid, device.Serial, device.FireWireGuid);
            _connected.Remove(device.MountPath);
            DeviceVolumeHold.Release(device.MountPath);
            DeviceDisconnected?.Invoke(device.MountPath);
        }

        // Pin the volume before announcing the device - on macOS the Finder sync agent
        // ejects an un-held iPod volume within seconds of mount.
        DeviceVolumeHold.Acquire(device.MountPath);

        // Etch the iTunes disk-use flag on every stock iPod we adopt: with it clear, Apple Mobile
        // Device Service ejects the volume after each iTunes session and only a physical replug
        // brings it back. OrgZ is in charge; iTunes is a guest.
        if (device.DeviceType == DeviceType.StockIPod && !device.IsUnreadable)
        {
            // An iPod that was never set up gets set up here - owned by this OrgZ library, disk use on,
            // an empty database ready to sync. Otherwise iTunes claims it, mounts it only to copy
            // tracks, and ejects it again when it is done.
            IPodSetup.PrepareIfNeeded(device);
            IPodSetup.RemoveOwnBackups(device.MountPath);
            IPodHostPrefs.EtchDiskUse(device.MountPath);
        }

        _connected[device.MountPath] = device;
        if (device.IsUnreadable)
        {
            _log.Warning("Device connected unreadable: {MountPath} - shown, nothing read or written until it can be read", device.MountPath);
            DeviceConnected?.Invoke(device);
            return;
        }
        if (ReadLabel(device.MountPath) is { } label)
        {
            lock (_labels)
            {
                _labels[device.MountPath] = label;
            }
        }
        if (device.DeviceType == DeviceType.StockIPod)
        {
            lock (_labels)
            {
                _hasControlFolder[device.MountPath] = Directory.Exists(Path.Combine(device.MountPath, "iPod_Control"));
            }
        }
        _log.Information("Device connected: {MountPath} Type={DeviceType} Name={Name} Model={Model} Serial={Serial} FreshState={Fresh}", device.MountPath, device.DeviceType, device.Name, device.Model, device.Serial, device.IsFreshState);
        DeviceConnected?.Invoke(device);
    }

    /// <summary>
    /// Whether two devices occupying the same mount path are the same physical unit.
    /// Compares the FireWire GUID first (the reliable per-unit id for iPods), then the
    /// serial; when neither shares a comparable identity a differing
    /// <see cref="ConnectedDevice.DeviceType"/> is taken as a swap, otherwise they're
    /// assumed identical (and we lean on the OS removal event to clear the old one).
    /// </summary>
    internal static bool IsSameConnectedDevice(ConnectedDevice a, ConnectedDevice b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        if (HasText(a.FireWireGuid) && HasText(b.FireWireGuid))
        {
            return string.Equals(a.FireWireGuid, b.FireWireGuid, StringComparison.OrdinalIgnoreCase);
        }

        if (HasText(a.Serial) && HasText(b.Serial))
        {
            return string.Equals(a.Serial, b.Serial, StringComparison.OrdinalIgnoreCase);
        }

        if (a.DeviceType != b.DeviceType)
        {
            return false;
        }

        return true;

        static bool HasText(string? s) => !string.IsNullOrWhiteSpace(s);
    }

    private static bool IsCdDrive(string mountPath)
    {
        try
        {
            return new DriveInfo(mountPath).DriveType == DriveType.CDRom;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Re-reads each connected device's volume label off the UI thread and raises
    /// <see cref="DeviceLabelChanged"/> for any that moved. One volume-information query per
    /// device, no file reads - and skipped entirely while the previous check is still running, so
    /// a wedged device can't stack up checks behind it.
    /// </summary>
    private void CheckLabels()
    {
        if (_connected.Count == 0 || Interlocked.Exchange(ref _labelCheckRunning, 1) == 1)
        {
            return;
        }

        var mounts = _connected.Keys.ToList();
        var unreadable = _connected.Values.Where(d => d.IsUnreadable).Select(d => d.MountPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Task.Run(() =>
        {
            try
            {
                foreach (var mount in mounts)
                {
                    // An iPod that came up unreadable usually comes good after it restarts - and when it
                    // does, the drive becomes readable without being removed. Identify it again then.
                    if (unreadable.Contains(mount))
                    {
                        bool ready;
                        try
                        {
                            ready = new DriveInfo(mount).IsReady;
                        }
                        catch
                        {
                            ready = false;
                        }
                        if (ready)
                        {
                            _log.Information("{Mount} can be read now - identifying it again", mount);
                            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            {
                                RemoveDrive(mount);
                                TryAddDrive(new DriveInfo(mount));
                            });
                        }
                        continue;
                    }

                    bool? hadControl;
                    lock (_labels)
                    {
                        hadControl = _hasControlFolder.TryGetValue(mount, out var had) ? had : null;
                    }
                    if (hadControl is { } before && Directory.Exists(mount))
                    {
                        var now = Directory.Exists(Path.Combine(mount, "iPod_Control"));
                        if (now != before)
                        {
                            _log.Information("{Mount} was reformatted in place (iPod_Control {Change}) - identifying it again", mount, now ? "appeared" : "vanished");
                            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            {
                                RemoveDrive(mount);
                                TryAddDrive(new DriveInfo(mount));
                            });
                            continue;
                        }
                    }

                    if (ReadLabel(mount) is not { } label)
                    {
                        continue;
                    }

                    string? previous;
                    lock (_labels)
                    {
                        _labels.TryGetValue(mount, out previous);
                        _labels[mount] = label;
                    }

                    if (previous is not null && !string.Equals(previous, label, StringComparison.Ordinal))
                    {
                        _log.Information("Volume label changed on {Mount}: \"{Old}\" -> \"{New}\"", mount, previous, label);
                        DeviceLabelChanged?.Invoke(mount, label);
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _labelCheckRunning, 0);
            }
        });
    }

    /// <summary>Identifies the device at <paramref name="mountPath"/> again from scratch - after OrgZ reformats it.</summary>
    internal void Reidentify(string mountPath)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            RemoveDrive(mountPath);
            TryAddDrive(new DriveInfo(mountPath));
        });
    }

    private static string? ReadLabel(string mountPath)
    {
        try
        {
            var label = new DriveInfo(mountPath).VolumeLabel;
            return string.IsNullOrWhiteSpace(label) ? null : label;
        }
        catch
        {
            return null;   // ejecting or unreadable: the removal event handles it
        }
    }

    private void RemoveDrive(string mountPath)
    {
        if (_connected.TryGetValue(mountPath, out var departed) && _connected.Remove(mountPath))
        {
            lock (_labels)
            {
                _labels.Remove(mountPath);
                _hasControlFolder.Remove(mountPath);
            }
            DeviceVolumeHold.Release(mountPath);
            _log.Information("Device disconnected: {MountPath}", mountPath);
            DeviceDisconnected?.Invoke(mountPath);

#if WINDOWS
            if (departed.DeviceType is DeviceType.StockIPod or DeviceType.RockboxIPod && AppleUsbNodeInLimbo())
            {
                _log.Warning("{Name} was ejected by iTunes/AMDS (USB node still present in limbo) - replug required", departed.Name);
                DeviceEjectedByHost?.Invoke(departed.Name);
            }
#endif
        }
    }

#if WINDOWS
    /// <summary>True when an Apple USB device is still enumerated but carries a Configuration
    /// Manager problem code (21 = "removal pending", the iTunes/AMDS eject). The volume is gone yet
    /// the hardware never left the bus - the signature of a host-side eject rather than an unplug.</summary>
    private static bool AppleUsbNodeInLimbo()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USB\\\\VID_05AC%' AND ConfigManagerErrorCode <> 0");
            return searcher.Get().Count > 0;
        }
        catch
        {
            return false;
        }
    }
#endif

#if WINDOWS
    private void OnVolumeEvent(object sender, EventArrivedEventArgs e)
    {
        var evt = e.NewEvent;
        var eventType = Convert.ToInt32(evt["EventType"]);
        var driveName = evt["DriveName"]?.ToString();

        if (string.IsNullOrEmpty(driveName))
        {
            _log.Verbose("WMI volume event with no DriveName; ignored");
            return;
        }

        // DriveName from WMI is like "E:" - append separator for DriveInfo
        var mountPath = driveName.EndsWith('\\') ? driveName : driveName + "\\";

        _log.Debug("WMI volume event: EventType={EventType} MountPath={MountPath}", eventType, mountPath);

        _ = Task.Run(async () =>
        {
            // CD-ROM drives go through a separate path: we fire CdDriveEvent and let the
            // subscriber re-scan disc media. Removable drives (iPods, Rockbox) go through
            // the DeviceFingerprint identification flow. The classification itself
            // (DriveInfo.DriveType) is volume I/O, which is exactly what must never touch
            // the UI thread - a wedged drive blocks it for minutes.
            if (IsCdDrive(mountPath))
            {
                _log.Debug("CD drive event for {MountPath} — deferring CD scan 750ms", mountPath);
                // Small delay so Windows has time to finish mounting the disc filesystem
                await Task.Delay(TimeSpan.FromMilliseconds(750));
                Avalonia.Threading.Dispatcher.UIThread.Post(() => CdDriveEvent?.Invoke());
                return;
            }

            if (eventType == 2)
            {
                // Give the drive a moment to fully mount before fingerprinting
                await Task.Delay(TimeSpan.FromMilliseconds(500));
                try
                {
                    TryAddDrive(new DriveInfo(mountPath));
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Drive {MountPath} not mountable 500ms after WMI arrival event", mountPath);
                }
            }
            else if (eventType == 3)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => RemoveDrive(mountPath));
            }
        });
    }
#endif

    public void Dispose()
    {
        try
        {
            _cdPollTimer?.Stop();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Error stopping CD poll timer");
        }
        _cdPollTimer = null;

#if WINDOWS
        try
        {
            _watcher?.Stop();
            _watcher?.Dispose();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Error tearing down WMI watcher");
        }
        _watcher = null;
#endif

        foreach (var w in _linuxMountWatchers)
        {
            try
            {
                w.EnableRaisingEvents = false;
                w.Dispose();
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Error tearing down Linux mount watcher at {Path}", w.Path);
            }
        }
        _linuxMountWatchers.Clear();
    }
}
