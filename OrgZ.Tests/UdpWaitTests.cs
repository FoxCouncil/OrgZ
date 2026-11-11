// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Net;
using System.Net.Sockets;
using OrgZ.Helpers;

namespace OrgZ.Tests;

/// <summary>
/// A thread that waits for a datagram must not stop another thread from closing the socket.
/// On macOS an open-ended blocking UDP receive does exactly that: Dispose never returns, and
/// closing an AirPlay speaker hung. These tests pin the wait that goes before the receive.
/// </summary>
public class UdpWaitTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static (Thread Thread, Func<bool?> Result) WaitOnThread(UdpClient udp, CancellationToken token)
    {
        bool? result = null;
        var started = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            started.Set();
            result = UdpWait.ForDatagram(udp.Client, token);
        })
        {
            IsBackground = true,
            Name = "udp wait under test",
        };
        thread.Start();
        started.Wait(Patience);

        return (thread, () => result);
    }

    [Fact]
    public async Task A_socket_closed_while_a_thread_waits_is_closed_and_the_thread_stops()
    {
        using var cts = new CancellationTokenSource();
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var (thread, result) = WaitOnThread(udp, cts.Token);
        await Task.Delay(UdpWait.SliceMilliseconds * 2);

        cts.Cancel();
        var close = Task.Run(udp.Dispose);

        Assert.Same(close, await Task.WhenAny(close, Task.Delay(Patience)));
        Assert.True(thread.Join(Patience));
        Assert.False(result());
    }

    [Fact]
    public async Task A_socket_closed_without_a_cancel_still_closes_and_the_thread_stops()
    {
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var (thread, _) = WaitOnThread(udp, CancellationToken.None);
        await Task.Delay(UdpWait.SliceMilliseconds * 2);

        var close = Task.Run(udp.Dispose);

        Assert.Same(close, await Task.WhenAny(close, Task.Delay(Patience)));

        // What the wait returns for a closed socket is the platform's business; the caller's
        // receive fails either way. It must return.
        Assert.True(thread.Join(Patience));
    }

    [Fact]
    public void A_cancel_alone_ends_the_wait()
    {
        using var cts = new CancellationTokenSource();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var (thread, result) = WaitOnThread(udp, cts.Token);

        cts.Cancel();

        Assert.True(thread.Join(Patience));
        Assert.False(result());
    }

    [Fact]
    public void A_datagram_ends_the_wait_and_can_then_be_read()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        var (thread, result) = WaitOnThread(udp, CancellationToken.None);

        using (var sender = new UdpClient())
        {
            sender.Send([1, 2, 3], 3, new IPEndPoint(IPAddress.Loopback, port));
        }

        Assert.True(thread.Join(Patience));
        Assert.True(result());

        var from = new IPEndPoint(IPAddress.Any, 0);
        Assert.Equal(new byte[] { 1, 2, 3 }, udp.Receive(ref from));
    }
}
