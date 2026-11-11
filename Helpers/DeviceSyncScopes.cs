// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Helpers;

/// <summary>
/// The cancellation scope of a sync gesture, one per device. The OUTERMOST sync on a device
/// makes the token and ends it; syncs nested in it (a device plan that runs its playlists)
/// use the same token, so one press of Cancel stops the whole gesture.
///
/// One scope per device, not one for the app: with a single shared token a sync to a second
/// device took the first device's token, and the first sync disposed it under the second.
/// Not thread-safe: every caller is on the UI thread.
/// </summary>
internal sealed class DeviceSyncScopes
{
    private readonly Dictionary<string, CancellationTokenSource> _open = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True while a sync gesture is running on this device.</summary>
    public bool IsOpen(string mountPath) => _open.ContainsKey(mountPath);

    /// <summary>
    /// Joins the device's running gesture, or starts one. <c>Owns</c> is true for the caller that
    /// started it; that caller ends it with <see cref="End"/>.
    /// </summary>
    public (CancellationToken Token, bool Owns) Begin(string mountPath)
    {
        if (_open.TryGetValue(mountPath, out var running))
        {
            return (running.Token, false);
        }

        var cts = new CancellationTokenSource();
        _open.Add(mountPath, cts);
        return (cts.Token, true);
    }

    public void End(string mountPath, bool owns)
    {
        if (owns && _open.Remove(mountPath, out var cts))
        {
            cts.Dispose();
        }
    }

    /// <summary>The Cancel button and app exit: every device's gesture stops.</summary>
    public void CancelAll()
    {
        foreach (var cts in _open.Values)
        {
            cts.Cancel();
        }
    }
}
