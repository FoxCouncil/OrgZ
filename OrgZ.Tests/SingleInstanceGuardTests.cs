// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Tests;

/// <summary>
/// One OrgZ per user session. The guard is claimed for real: named kernel objects on
/// Windows, a name on a real D-Bus daemon on Linux. Each test claims a scope of its own, so
/// it neither meets nor signals an OrgZ that runs on this computer.
///
/// "A second launch" is a second claim of the same scope. The system refuses it for the same
/// reason it refuses another process: the name is taken.
/// </summary>
public sealed class SingleInstanceGuardTests : IDisposable
{
    private readonly string _scope = "com.foxcouncil.orgz.test" + Guid.NewGuid().ToString("N");
    private readonly List<Action> _unsubscribe = [];

    public void Dispose()
    {
        foreach (var unsubscribe in _unsubscribe)
        {
            unsubscribe();
        }

        SingleInstanceGuard.Release();
    }

    /// <summary>Counts the requests to come forward that reach the first instance.</summary>
    private Func<int> CountRestoreRequests()
    {
        var count = 0;
        void OnRestore() => Interlocked.Increment(ref count);
        SingleInstanceGuard.RestoreRequested += OnRestore;
        _unsubscribe.Add(() => SingleInstanceGuard.RestoreRequested -= OnRestore);
        return () => Volatile.Read(ref count);
    }

    private static void WaitUntil(Func<bool> done, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for " + what);
            Thread.Sleep(20);
        }
    }

    // ── Windows ───────────────────────────────────────────────

    [SkippableFact]
    public void On_Windows_a_second_launch_is_refused_and_the_first_is_asked_to_come_forward()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The mutex and the doorbell event are the Windows guard.");
        var requests = CountRestoreRequests();

        var first = SingleInstanceGuard.TryAcquirePrimary(_scope, busAddress: null);
        Assert.Equal(0, requests());   // the first launch asks nobody

        var second = SingleInstanceGuard.TryAcquirePrimary(_scope, busAddress: null);

        Assert.True(first);
        Assert.False(second);
        WaitUntil(() => requests() == 1, "the request to come forward");
    }

    [SkippableFact]
    public void On_Windows_each_refused_launch_asks_once()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The mutex and the doorbell event are the Windows guard.");
        var requests = CountRestoreRequests();
        Assert.True(SingleInstanceGuard.TryAcquirePrimary(_scope, busAddress: null));

        for (var launch = 1; launch <= 3; launch++)
        {
            Assert.False(SingleInstanceGuard.TryAcquirePrimary(_scope, busAddress: null));
            var expected = launch;
            WaitUntil(() => requests() == expected, $"request {expected}");
        }

        Thread.Sleep(200);
        Assert.Equal(3, requests());
    }

    [SkippableFact]
    public void On_Windows_the_next_launch_after_the_first_has_exited_is_the_first_again()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The mutex and the doorbell event are the Windows guard.");
        var requests = CountRestoreRequests();
        Assert.True(SingleInstanceGuard.TryAcquirePrimary(_scope, busAddress: null));

        SingleInstanceGuard.Release();
        var next = SingleInstanceGuard.TryAcquirePrimary(_scope, busAddress: null);

        Assert.True(next);
        Thread.Sleep(200);
        Assert.Equal(0, requests());   // nobody was running, so nobody was asked
    }

    // ── Linux ─────────────────────────────────────────────────

    [SkippableFact]
    public async Task On_Linux_a_second_launch_is_refused_and_the_running_OrgZ_is_asked_to_raise_its_window()
    {
        using var bus = PrivateBus.StartOrSkip();

        // The running OrgZ answers "raise" through its media-keys service on the same bus.
        using var running = new MprisService(bus.Address);
        await running.InitializeAsync();
        var raises = 0;
        running.RaiseRequested += () => Interlocked.Increment(ref raises);

        var first = SingleInstanceGuard.TryAcquirePrimary(_scope, bus.Address);
        Assert.Equal(0, Volatile.Read(ref raises));

        var second = SingleInstanceGuard.TryAcquirePrimary(_scope, bus.Address);

        Assert.True(first);
        Assert.False(second);
        WaitUntil(() => Volatile.Read(ref raises) == 1, "the request to raise the window");
    }

    [SkippableFact]
    public void On_Linux_the_next_launch_after_the_first_has_exited_is_the_first_again()
    {
        using var bus = PrivateBus.StartOrSkip();
        Assert.True(SingleInstanceGuard.TryAcquirePrimary(_scope, bus.Address));

        SingleInstanceGuard.Release();

        Assert.True(SingleInstanceGuard.TryAcquirePrimary(_scope, bus.Address));
    }

    [SkippableFact]
    public void On_Linux_with_no_bus_to_reach_OrgZ_still_starts()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The bus name is the Linux guard.");
        var folder = Path.Combine(Path.GetTempPath(), "orgz-nobus-" + Guid.NewGuid().ToString("N")[..8]);

        Assert.True(SingleInstanceGuard.TryAcquirePrimary(_scope, "unix:path=" + Path.Combine(folder, "bus")));
    }

    // ── macOS ─────────────────────────────────────────────────

    [SkippableFact]
    public void On_macOS_the_system_is_the_guard_and_every_launch_goes_on()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "LaunchServices is the macOS guard.");

        Assert.True(SingleInstanceGuard.TryAcquirePrimary(_scope, busAddress: null));
        Assert.True(SingleInstanceGuard.TryAcquirePrimary(_scope, busAddress: null));
    }
}
