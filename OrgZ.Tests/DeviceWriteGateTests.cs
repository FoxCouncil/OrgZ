// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// One writer at a time per device. A sync, a drag in the device list and a "Remove from iPod"
/// each start on their own; every one reads the device's database, changes it and writes it
/// back. These tests pin the order that keeps two of them from losing a change: the second
/// waits, then runs.
/// </summary>
public class DeviceWriteGateTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static string Mount() => Path.Combine(Path.GetTempPath(), "orgz-gate-" + Guid.NewGuid().ToString("N"));

    private static async Task<T> Within<T>(Task<T> task)
    {
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(Patience)));
        return await task;
    }

    private static async Task Within(Task task)
    {
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(Patience)));
        await task;
    }

    [Fact]
    public async Task Writers_of_one_device_never_run_at_the_same_time()
    {
        var mount = Mount();
        int inside = 0, most = 0;

        var writers = Enumerable.Range(0, 24).Select(_ => Task.Run(() => DeviceWriteGate.RunAsync(mount, async () =>
        {
            most = Math.Max(most, Interlocked.Increment(ref inside));
            await Task.Delay(5);
            Interlocked.Decrement(ref inside);
        })));

        await Within(Task.WhenAll(writers));

        Assert.Equal(1, most);
    }

    [Fact]
    public async Task A_writer_that_arrives_during_a_write_runs_after_it()
    {
        var mount = Mount();
        var order = new List<string>();
        var firstIsIn = new TaskCompletionSource();
        var letFirstFinish = new TaskCompletionSource();

        var first = DeviceWriteGate.RunAsync(mount, async () =>
        {
            firstIsIn.SetResult();
            await letFirstFinish.Task;
            lock (order) { order.Add("sync"); }
        });
        await Within(firstIsIn.Task);

        var second = DeviceWriteGate.RunAsync(mount, () =>
        {
            lock (order) { order.Add("reorder"); }
            return Task.CompletedTask;
        });

        await Task.Delay(100);
        Assert.False(second.IsCompleted);

        letFirstFinish.SetResult();
        await Within(Task.WhenAll(first, second));

        Assert.Equal(["sync", "reorder"], order);
    }

    [Fact]
    public async Task Two_devices_do_not_wait_for_each_other()
    {
        var holdA = new TaskCompletionSource();
        var aIsIn = new TaskCompletionSource();

        var a = DeviceWriteGate.RunAsync(Mount(), async () =>
        {
            aIsIn.SetResult();
            await holdA.Task;
        });
        await Within(aIsIn.Task);

        await Within(DeviceWriteGate.RunAsync(Mount(), () => Task.CompletedTask));

        holdA.SetResult();
        await Within(a);
    }

    [Fact]
    public async Task One_device_named_two_ways_is_one_device()
    {
        var mount = Mount();
        var hold = new TaskCompletionSource();
        var isIn = new TaskCompletionSource();

        var first = DeviceWriteGate.RunAsync(mount, async () =>
        {
            isIn.SetResult();
            await hold.Task;
        });
        await Within(isIn.Task);

        var second = DeviceWriteGate.RunAsync(mount.ToUpperInvariant() + Path.DirectorySeparatorChar, () => Task.CompletedTask);
        await Task.Delay(100);
        Assert.False(second.IsCompleted);

        hold.SetResult();
        await Within(Task.WhenAll(first, second));
    }

    [Fact]
    public async Task A_write_made_inside_a_write_on_the_same_device_does_not_wait_for_itself()
    {
        var mount = Mount();

        // A podcast push removes a stale episode: one write that calls another, here across
        // Task.Run as the tiers do.
        var result = await Within(DeviceWriteGate.RunAsync(mount, () => Task.Run(() => DeviceWriteGate.RunAsync(mount, () =>
        {
            Assert.True(DeviceWriteGate.CallerHolds(mount));
            return Task.FromResult(42);
        }))));

        Assert.Equal(42, result);
        Assert.False(DeviceWriteGate.CallerHolds(mount));
    }

    [Fact]
    public async Task Work_a_writer_started_and_left_behind_queues_like_any_other_writer()
    {
        var mount = Mount();
        var holderLeft = new TaskCompletionSource();
        Task<bool>? orphan = null;

        await Within(DeviceWriteGate.RunAsync(mount, () =>
        {
            // Started inside the write, not awaited by it. It carries the holder's context.
            orphan = Task.Run(async () =>
            {
                await holderLeft.Task;
                return DeviceWriteGate.CallerHolds(mount);
            });
            return Task.CompletedTask;
        }));

        holderLeft.SetResult();

        Assert.False(await Within(orphan!));
    }

    [Fact]
    public async Task A_failed_write_lets_the_next_one_in()
    {
        var mount = Mount();

        await Assert.ThrowsAsync<InvalidOperationException>(() => DeviceWriteGate.RunAsync(mount, () => throw new InvalidOperationException("device unplugged")));

        await Within(DeviceWriteGate.RunAsync(mount, () => Task.CompletedTask));
    }

    [Fact]
    public async Task A_cancelled_wait_never_runs_and_does_not_keep_the_device()
    {
        var mount = Mount();
        var hold = new TaskCompletionSource();
        var isIn = new TaskCompletionSource();
        using var cts = new CancellationTokenSource();
        bool ran = false;

        var holder = DeviceWriteGate.RunAsync(mount, async () =>
        {
            isIn.SetResult();
            await hold.Task;
        });
        await Within(isIn.Task);

        var waiting = DeviceWriteGate.RunAsync(mount, () =>
        {
            ran = true;
            return Task.CompletedTask;
        }, cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        hold.SetResult();
        await Within(holder);

        Assert.False(ran);
        await Within(DeviceWriteGate.RunAsync(mount, () => Task.CompletedTask));
    }

    [Fact]
    public async Task The_blocking_form_waits_for_a_write_and_the_write_does_not_need_the_blocked_thread()
    {
        var mount = Mount();
        var order = new List<string>();
        var isIn = new TaskCompletionSource();

        var write = DeviceWriteGate.RunAsync(mount, async () =>
        {
            isIn.SetResult();
            await Task.Delay(150);
            lock (order) { order.Add("remove"); }
        });
        await Within(isIn.Task);

        // A batch commit in Dispose: it blocks its thread until the running write is done.
        var commit = Task.Run(() => DeviceWriteGate.Run(mount, () =>
        {
            lock (order) { order.Add("commit"); }
        }));

        await Within(Task.WhenAll(write, commit));

        Assert.Equal(["remove", "commit"], order);
    }

    [Fact]
    public void The_blocking_form_inside_a_blocking_write_does_not_wait_for_itself()
    {
        var mount = Mount();

        var result = DeviceWriteGate.Run(mount, () => DeviceWriteGate.Run(mount, () => 7));

        Assert.Equal(7, result);
        Assert.False(DeviceWriteGate.CallerHolds(mount));
    }
}
