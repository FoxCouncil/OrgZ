// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Serilog;

namespace OrgZ.Services;

/// <summary>
/// Keeps a connected device's volume mounted by holding an open handle on a file inside it.
///
/// Windows: only while OrgZ is writing to the device (<see cref="During"/>). An eject is refused while
/// any handle on the volume is open, so a sync can't have the drive pulled out from under it. OrgZ opens
/// a file of its own (<c>/.orgz/volume-hold</c>) that nothing else ever writes - holding the iTunesDB
/// instead would block OrgZ's own replace-in-place saves, which Windows can't do over an open file.
/// It is not held the rest of the time: an open handle also stops an iTunes restore, a format or a disk
/// check, all of which lock the volume (iTunes reports it as restore error 1418). The eject Apple Mobile
/// Device Service does after an iTunes session is prevented by the disk use flag OrgZ sets instead.
///
/// macOS: Finder's device-sync stack (AMPDevicesAgent, the iTunes successor)
/// auto-attaches to every classic iPod on mount and - when the device isn't flagged for
/// disk use - ejects the volume seconds later. Its unmount is non-forced, so a single open
/// handle makes it fail with "busy" and the volume stays: the same possession model iTunes
/// used - hold the device while in use, eject deliberately. Validated on hardware
/// 2026-07-06 (Video 5.5G on macOS 26: unheld volume ejected within ~2-13s of every mount,
/// held volume survived indefinitely). No-op on Windows/Linux, where nothing contests the
/// mount.
/// </summary>
public static class DeviceVolumeHold
{
    private static readonly ILogger _log = Logging.For("DeviceVolumeHold");
    private static readonly object _sync = new();
    private static readonly Dictionary<string, FileStream> _holds = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> _writers = new(StringComparer.Ordinal);
    private static long _session;   // bumped by every release, so a write that outlives an eject can't end a later hold
    private static readonly Dictionary<string, long> _sessions = new(StringComparer.Ordinal);

    // Any one open handle keeps the volume busy; tried in order. The iTunesDB rewrite is an
    // atomic temp+rename, which POSIX allows over an open handle - the held (now unlinked)
    // inode still pins the volume.
    private static readonly string[][] _candidateFiles =
    [
        ["iPod_Control", "iTunes", "iTunesDB"],
        [".rockbox", "rockbox-info.txt"],
    ];

    private const string WindowsHoldFile = "volume-hold";

    public static void Acquire(string mountPath)
    {
        if (string.IsNullOrWhiteSpace(mountPath))
        {
            return;
        }

        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        lock (_sync)
        {
            if (_holds.ContainsKey(mountPath))
            {
                return;
            }

            foreach (var candidate in _candidateFiles)
            {
                var path = Path.Combine([mountPath, .. candidate]);
                if (!File.Exists(path))
                {
                    continue;
                }

                try
                {
                    _holds[mountPath] = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    _log.Debug("Volume hold acquired: {MountPath} via {File}", mountPath, path);
                    return;
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Volume hold open failed for {Path}", path);
                }
            }

            _log.Debug("No holdable file found on {MountPath} — volume unprotected against auto-eject", mountPath);
        }
    }

    /// <summary>
    /// Holds the volume for as long as the returned object lives - wrap a sync, erase or other write in it.
    /// Nested writes share one hold, released when the outermost ends. On macOS the volume is already held
    /// from connect to eject, so this does nothing there.
    /// </summary>
    public static IDisposable During(string mountPath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(mountPath))
        {
            return NoHold.Instance;
        }

        lock (_sync)
        {
            if (!_sessions.TryGetValue(mountPath, out var session))
            {
                session = ++_session;
                _sessions[mountPath] = session;
            }
            _writers[mountPath] = _writers.GetValueOrDefault(mountPath) + 1;
            AcquireWindows(mountPath);
            return new WriteHold(mountPath, session);
        }
    }

    private sealed class WriteHold(string mountPath, long session) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }
            lock (_sync)
            {
                if (!_sessions.TryGetValue(mountPath, out var current) || current != session || !_writers.TryGetValue(mountPath, out var count))
                {
                    return;   // already released by an eject or disconnect
                }
                if (count > 1)
                {
                    _writers[mountPath] = count - 1;
                    return;
                }
                Release(mountPath);   // inside the lock, so a write starting this instant can't lose its hold
            }
        }
    }

    private sealed class NoHold : IDisposable
    {
        public static readonly NoHold Instance = new();
        public void Dispose() { }
    }

    internal static bool IsHeld(string mountPath)
    {
        lock (_sync)
        {
            return _holds.ContainsKey(mountPath);
        }
    }

    private static void AcquireWindows(string mountPath)
    {
        lock (_sync)
        {
            if (_holds.ContainsKey(mountPath))
            {
                return;
            }

            try
            {
                var dir = Path.Combine(mountPath, ".orgz");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, WindowsHoldFile);
                _holds[mountPath] = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                _log.Debug("Volume hold acquired: {MountPath} via {File}", mountPath, path);
            }
            catch (Exception ex)
            {
                // Read-only or full volume: the device still works, it just isn't protected from an eject.
                _log.Warning(ex, "Volume hold unavailable on {MountPath}", mountPath);
            }
        }
    }

    public static void Release(string mountPath)
    {
        if (string.IsNullOrWhiteSpace(mountPath))
        {
            return;
        }

        lock (_sync)
        {
            _writers.Remove(mountPath);
            _sessions.Remove(mountPath);
            if (_holds.Remove(mountPath, out var stream))
            {
                stream.Dispose();
                _log.Debug("Volume hold released: {MountPath}", mountPath);
            }
        }
    }
}
