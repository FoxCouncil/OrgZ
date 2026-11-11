// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Services;

/// <summary>
/// One writer at a time per device. Every device write is a read of the device's database, a
/// change, and a write back; two of those at once lose one change or tear the database. A sync,
/// a drag in the device list and a "Remove from iPod" all start on their own, so the order is
/// kept here and not by the callers: a write that arrives while another runs waits, then runs.
///
/// The gate is keyed by mount path because <see cref="IPodDevice.For"/> makes a new tier object
/// per call. It is re-entrant along one logical call chain (a podcast push that removes a stale
/// episode), including across <c>Task.Run</c>.
/// </summary>
internal static class DeviceWriteGate
{
    private sealed class Lease(string mountPath, Lease? outer)
    {
        public string MountPath { get; } = mountPath;
        public Lease? Outer { get; } = outer;

        /// <summary>
        /// Set when the holder leaves. The lease travels with the execution context, so work the
        /// holder started and did not wait for still sees it afterwards. That work must queue
        /// like any other writer.
        /// </summary>
        public volatile bool Released;
    }

    private static readonly Dictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly AsyncLocal<Lease?> _held = new();

    private static SemaphoreSlim GateFor(string mountPath)
    {
        lock (_gates)
        {
            if (!_gates.TryGetValue(mountPath, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _gates.Add(mountPath, gate);
            }

            return gate;
        }
    }

    private static string KeyFor(string mountPath) => mountPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>True when the calling chain already holds the gate for this device.</summary>
    internal static bool CallerHolds(string mountPath)
    {
        var key = KeyFor(mountPath);
        for (var lease = _held.Value; lease is not null; lease = lease.Outer)
        {
            if (!lease.Released && string.Equals(lease.MountPath, key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Runs <paramref name="body"/> as the only writer of the device. Waits for a writer that is
    /// already running. The body runs on the thread pool, so the holder never needs the thread of
    /// a caller that blocks in <see cref="Run{T}"/>.
    /// </summary>
    public static async Task<T> RunAsync<T>(string mountPath, Func<Task<T>> body, CancellationToken ct = default)
    {
        if (CallerHolds(mountPath))
        {
            return await body().ConfigureAwait(false);
        }

        var key = KeyFor(mountPath);
        var gate = GateFor(key);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        // Set inside this async method: the value flows into the body and into what the body
        // starts, and is gone again for the caller when this method returns.
        var lease = new Lease(key, _held.Value);
        _held.Value = lease;
        try
        {
            return await Task.Run(body).ConfigureAwait(false);
        }
        finally
        {
            lease.Released = true;
            gate.Release();
        }
    }

    public static Task RunAsync(string mountPath, Func<Task> body, CancellationToken ct = default)
        => RunAsync<object?>(mountPath, async () =>
        {
            await body().ConfigureAwait(false);
            return null;
        }, ct);

    /// <summary>
    /// The blocking form, for work that cannot be awaited (the commit in a batch scope's Dispose).
    /// </summary>
    public static T Run<T>(string mountPath, Func<T> body)
    {
        if (CallerHolds(mountPath))
        {
            return body();
        }

        var key = KeyFor(mountPath);
        var gate = GateFor(key);
        gate.Wait();

        var outer = _held.Value;
        var lease = new Lease(key, outer);
        _held.Value = lease;
        try
        {
            return body();
        }
        finally
        {
            lease.Released = true;
            _held.Value = outer;
            gate.Release();
        }
    }

    public static void Run(string mountPath, Action body)
        => Run<object?>(mountPath, () =>
        {
            body();
            return null;
        });
}
