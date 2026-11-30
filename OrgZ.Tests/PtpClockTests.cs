// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using OrgZ.Services.AudioOutput.AirPlay;

namespace OrgZ.Tests;

/// <summary>
/// The PTP clock an AirPlay 2 speaker sets its time by, over real UDP sockets on loopback.
/// A stand-in speaker listens on two ports, sends the requests a real one sends, and reads
/// what the clock sends back. The app's clock uses the standard ports 319 and 320; here each
/// side gets ports of its own, because two programs on one computer cannot share them.
/// </summary>
[Collection(RealSocketCollection.Name)]
public sealed class PtpClockTests : IDisposable
{
    private const ulong ClockId = 0x0011223344556677;
    private const int Header = 34;

    private const byte Sync = 0x0;
    private const byte DelayReq = 0x1;
    private const byte PdelayReq = 0x2;
    private const byte PdelayResp = 0x3;
    private const byte FollowUp = 0x8;
    private const byte DelayResp = 0x9;
    private const byte PdelayRespFollowUp = 0xA;
    private const byte Announce = 0xB;
    private const byte Signaling = 0xC;

    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    private readonly UdpClient _speakerEvent = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly UdpClient _speakerGeneral = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly ConcurrentQueue<(bool OnEventPort, byte[] Bytes, long At)> _heard = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly PtpClock _clock;

    public PtpClockTests()
    {
        _clock = new PtpClock(ClockId, new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, 0), PortOf(_speakerEvent), PortOf(_speakerGeneral));
        _ = ListenAsync(_speakerEvent, onEventPort: true);
        _ = ListenAsync(_speakerGeneral, onEventPort: false);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _clock.Dispose();
        _speakerEvent.Dispose();
        _speakerGeneral.Dispose();
        _stop.Dispose();
    }

    private static int PortOf(UdpClient socket) => ((IPEndPoint)socket.Client.LocalEndPoint!).Port;

    private async Task ListenAsync(UdpClient socket, bool onEventPort)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var packet = await socket.ReceiveAsync(_stop.Token);
                _heard.Enqueue((onEventPort, packet.Buffer, Stopwatch.GetTimestamp()));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // The test is over.
        }
    }

    private static byte TypeOf(byte[] message) => (byte)(message[0] & 0x0F);

    private static ushort SequenceOf(byte[] message) => BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(30));

    private List<(bool OnEventPort, byte[] Bytes, long At)> Heard(byte type) => [.. _heard.Where(m => TypeOf(m.Bytes) == type)];

    private List<(bool OnEventPort, byte[] Bytes, long At)> WaitFor(byte type, int count, string what)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var found = Heard(type);
            if (found.Count >= count)
            {
                return found;
            }

            Assert.True(clock.Elapsed < Soon, $"Timed out waiting for {what}: {found.Count} of {count} came");
            Thread.Sleep(10);
        }
    }

    /// <summary>A request as a speaker sends it: the 34-byte header with the speaker's identity, then a body.</summary>
    private static byte[] Request(byte type, ushort sequence, int bodyLength, ulong speakerClock = 0xAABBCCDDEEFF0011, ushort speakerPort = 0x8005)
    {
        var message = new byte[Header + bodyLength];
        message[0] = (byte)(0x10 | type);
        message[1] = 0x02;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), (ushort)message.Length);
        BinaryPrimitives.WriteUInt64BigEndian(message.AsSpan(20), speakerClock);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(28), speakerPort);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(30), sequence);
        return message;
    }

    private void SendToEventPort(byte[] message) => _speakerEvent.Send(message, message.Length, new IPEndPoint(IPAddress.Loopback, _clock.LocalEventPort));

    private void SendToGeneralPort(byte[] message) => _speakerGeneral.Send(message, message.Length, new IPEndPoint(IPAddress.Loopback, _clock.LocalGeneralPort));

    /// <summary>The time a PTP timestamp field holds, in nanoseconds.</summary>
    private static ulong TimeAt(byte[] message, int offset)
    {
        var seconds = ((ulong)BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset)) << 32) | BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(offset + 2));
        return (seconds * 1_000_000_000) + BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(offset + 6));
    }

    // ── What the clock sends by itself ────────────────────────

    [Fact]
    public void A_speaker_that_was_not_registered_is_sent_nothing()
    {
        Thread.Sleep(700);

        Assert.Empty(_heard);
    }

    [Fact]
    public void A_registered_speaker_gets_an_announce_at_once_and_then_each_second()
    {
        var registered = Stopwatch.GetTimestamp();
        _clock.AddPeer(IPAddress.Loopback);

        var announces = WaitFor(Announce, 3, "three announces");

        Assert.All(announces, a => Assert.False(a.OnEventPort));
        Assert.True(Stopwatch.GetElapsedTime(registered, announces[0].At) < TimeSpan.FromMilliseconds(400), "The first announce waited for the timer");

        // The immediate one and the timer's first can be close together; from then on, one per second.
        Assert.InRange(Stopwatch.GetElapsedTime(announces[1].At, announces[2].At).TotalMilliseconds, 800, 1400);
        Assert.Equal(announces.Count, announces.Select(a => SequenceOf(a.Bytes)).Distinct().Count());
    }

    [Fact]
    public void The_announce_names_this_clock_as_grandmaster_with_the_values_an_Apple_sender_announces()
    {
        _clock.AddPeer(IPAddress.Loopback);

        var announce = WaitFor(Announce, 1, "an announce")[0].Bytes;
        var body = announce.AsSpan(Header);

        Assert.Equal(Header + 30 + 12, announce.Length);
        Assert.Equal(37, BinaryPrimitives.ReadInt16BigEndian(body[10..]));                 // UTC offset
        Assert.Equal(248, body[13]);                                                       // priority 1
        Assert.Equal(0xF821436Au, BinaryPrimitives.ReadUInt32BigEndian(body[14..]));       // clock quality
        Assert.Equal(235, body[18]);                                                       // priority 2
        Assert.Equal(ClockId, BinaryPrimitives.ReadUInt64BigEndian(body[19..]));           // grandmaster
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(body[27..]));                 // steps removed
        Assert.Equal(0xA0, body[29]);                                                      // time source
        Assert.Equal(0x0008, BinaryPrimitives.ReadUInt16BigEndian(body[30..]));            // path trace
        Assert.Equal(8, BinaryPrimitives.ReadUInt16BigEndian(body[32..]));
        Assert.Equal(ClockId, BinaryPrimitives.ReadUInt64BigEndian(body[34..]));
        Assert.Equal(0ul, TimeAt(announce, Header));                                       // an announce carries no time
    }

    [Fact]
    public void Sync_and_its_follow_up_come_eight_times_a_second_as_pairs_with_one_sequence_number()
    {
        _clock.AddPeer(IPAddress.Loopback);

        var followUps = WaitFor(FollowUp, 12, "twelve follow-ups");
        var syncs = Heard(Sync);

        Assert.All(syncs, s => Assert.True(s.OnEventPort));
        Assert.All(followUps, f => Assert.False(f.OnEventPort));

        // Every follow-up belongs to a sync that came before it.
        var syncNumbers = syncs.Select(s => SequenceOf(s.Bytes)).ToList();
        Assert.All(followUps, f => Assert.Contains(SequenceOf(f.Bytes), syncNumbers));
        Assert.Equal(syncNumbers.Count, syncNumbers.Distinct().Count());

        // Two-step: the sync carries no time, the follow-up carries the time the sync left.
        Assert.All(syncs, s => Assert.Equal(0ul, TimeAt(s.Bytes, Header)));

        // 125 ms apart, on the clock's own timeline and on the wall clock.
        var first = followUps[1];
        var last = followUps[11];
        var onTheWire = Stopwatch.GetElapsedTime(first.At, last.At).TotalMilliseconds;
        var inTheMessages = (TimeAt(last.Bytes, Header) - TimeAt(first.Bytes, Header)) / 1_000_000.0;
        // Ten steps of 125 ms are 1250 ms. The low limit is firm: never faster than eight a
        // second. The high limit has room for a loaded build server, where the timer came
        // late (1988 ms on a hosted macOS runner), and is still under ten steps of 250 ms.
        Assert.InRange(onTheWire, 1000, 2400);
        Assert.InRange(inTheMessages - onTheWire, -60, 60);          // the times in the messages advance as real time does
    }

    [Fact]
    public void Every_message_carries_the_header_an_Apple_speaker_needs()
    {
        _clock.AddPeer(IPAddress.Loopback);
        SendToGeneralPort(Request(Signaling, 1, bodyLength: 10));
        SendToEventPort(Request(DelayReq, 2, bodyLength: 10));
        SendToEventPort(Request(PdelayReq, 3, bodyLength: 20));

        foreach (var type in new[] { Announce, Sync, FollowUp, Signaling, DelayResp, PdelayResp, PdelayRespFollowUp })
        {
            var message = WaitFor(type, 1, $"a message of type 0x{type:X}")[0].Bytes;

            Assert.Equal(0x10, message[0] & 0xF0);                                                   // the gPTP profile mark
            Assert.Equal(2, message[1]);                                                             // PTP version 2
            Assert.Equal(message.Length, BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(2)));   // the length it claims is its length
            Assert.Equal(0, message[4]);                                                             // domain 0
            var flags = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(6));
            Assert.True((flags & 0x0008) != 0, $"type 0x{type:X} has no TIMESCALE flag");
            Assert.True((flags & 0x0400) != 0, $"type 0x{type:X} has no UNICAST flag");
            Assert.Equal(ClockId, BinaryPrimitives.ReadUInt64BigEndian(message.AsSpan(20)));
            Assert.Equal(0x8004, BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(28)));
        }
    }

    // ── What the clock answers ────────────────────────────────

    [Fact]
    public void A_request_for_unicast_service_is_granted_to_the_port_that_asked_and_the_grant_is_renewed()
    {
        _clock.AddPeer(IPAddress.Loopback);

        SendToGeneralPort(Request(Signaling, 7, bodyLength: 10, speakerClock: 0x1020304050607080, speakerPort: 0x0009));
        var grants = WaitFor(Signaling, 3, "the grant and two renewals");

        foreach (var grant in grants.Select(g => g.Bytes))
        {
            Assert.Equal(106, grant.Length);                                                            // the length of the grant a Mac sends
            Assert.Equal(0x1020304050607080ul, BinaryPrimitives.ReadUInt64BigEndian(grant.AsSpan(Header)));   // for the port that asked
            Assert.Equal(0x0009, BinaryPrimitives.ReadUInt16BigEndian(grant.AsSpan(Header + 8)));

            // Two organization TLVs of Apple's, each as long as it says, and no byte after them.
            var at = Header + 10;
            foreach (var expectedLength in new[] { 22, 32 })
            {
                Assert.Equal(0x0003, BinaryPrimitives.ReadUInt16BigEndian(grant.AsSpan(at)));
                Assert.Equal(expectedLength, BinaryPrimitives.ReadUInt16BigEndian(grant.AsSpan(at + 2)));
                Assert.Equal([0x00, 0x0D, 0x93], grant.AsSpan(at + 4, 3).ToArray());
                at += 4 + expectedLength;
            }

            Assert.Equal(grant.Length, at);
        }

        Assert.False(grants[0].OnEventPort);
        Assert.Equal(3, grants.Select(g => SequenceOf(g.Bytes)).Distinct().Count());
        Assert.InRange(Stopwatch.GetElapsedTime(grants[1].At, grants[2].At).TotalMilliseconds, 800, 1400);
    }

    [Fact]
    public void A_delay_request_is_answered_with_the_time_it_arrived_for_the_port_that_asked()
    {
        _clock.AddPeer(IPAddress.Loopback);
        var before = PtpClock.NowNanoseconds();

        SendToEventPort(Request(DelayReq, 4242, bodyLength: 10, speakerClock: 0x1020304050607080, speakerPort: 0x0009));
        var answer = WaitFor(DelayResp, 1, "the delay response")[0];
        var after = PtpClock.NowNanoseconds();

        Assert.False(answer.OnEventPort);
        Assert.Equal(Header + 20, answer.Bytes.Length);
        Assert.Equal(4242, SequenceOf(answer.Bytes));
        Assert.InRange(TimeAt(answer.Bytes, Header), before, after);
        Assert.Equal(0x1020304050607080ul, BinaryPrimitives.ReadUInt64BigEndian(answer.Bytes.AsSpan(Header + 10)));
        Assert.Equal(0x0009, BinaryPrimitives.ReadUInt16BigEndian(answer.Bytes.AsSpan(Header + 18)));
    }

    [Fact]
    public void A_peer_delay_request_is_answered_on_the_event_port_and_followed_up_on_the_general_port()
    {
        _clock.AddPeer(IPAddress.Loopback);
        var before = PtpClock.NowNanoseconds();

        SendToEventPort(Request(PdelayReq, 77, bodyLength: 20, speakerClock: 0x1020304050607080, speakerPort: 0x0009));
        var answer = WaitFor(PdelayResp, 1, "the peer-delay response")[0];
        var followUp = WaitFor(PdelayRespFollowUp, 1, "its follow-up")[0];
        var after = PtpClock.NowNanoseconds();

        Assert.True(answer.OnEventPort);
        Assert.False(followUp.OnEventPort);

        foreach (var message in new[] { answer.Bytes, followUp.Bytes })
        {
            Assert.Equal(77, SequenceOf(message));
            Assert.InRange(TimeAt(message, Header), before, after);
            Assert.Equal(0x1020304050607080ul, BinaryPrimitives.ReadUInt64BigEndian(message.AsSpan(Header + 10)));
            Assert.Equal(0x0009, BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(Header + 18)));
        }

        Assert.True(TimeAt(followUp.Bytes, Header) >= TimeAt(answer.Bytes, Header));
    }

    [Fact]
    public void A_sender_that_no_session_registered_gets_no_answer_to_any_request()
    {
        // Nobody is registered. Each of these is answered for a registered speaker.
        SendToGeneralPort(Request(Signaling, 1, bodyLength: 10));
        SendToEventPort(Request(DelayReq, 2, bodyLength: 10));
        SendToEventPort(Request(PdelayReq, 3, bodyLength: 20));
        Thread.Sleep(600);

        Assert.Empty(_heard);

        // And it is not remembered as a speaker to renew a grant for.
        Thread.Sleep(1200);
        Assert.Empty(_heard);
    }

    [Fact]
    public void A_speaker_that_was_removed_is_sent_nothing_more()
    {
        _clock.AddPeer(IPAddress.Loopback);
        SendToGeneralPort(Request(Signaling, 1, bodyLength: 10));
        WaitFor(Signaling, 1, "the grant");
        WaitFor(FollowUp, 2, "sync traffic");

        _clock.RemovePeer(IPAddress.Loopback);
        Thread.Sleep(300);   // what was on its way when the speaker was removed
        _heard.Clear();
        Thread.Sleep(1500);  // longer than every timer of the clock

        Assert.Empty(_heard);
    }

    [Fact]
    public void Damaged_packets_do_not_stop_the_clock()
    {
        _clock.AddPeer(IPAddress.Loopback);
        var random = new Random(20261126);

        for (var n = 0; n < 2000; n++)
        {
            var junk = new byte[random.Next(0, 80)];
            random.NextBytes(junk);
            if ((n & 1) == 0)
            {
                SendToEventPort(junk);
            }
            else
            {
                SendToGeneralPort(junk);
            }
        }

        // Each real message type, cut one byte short of what its handler reads.
        foreach (var type in new[] { DelayReq, PdelayReq, Signaling, Announce })
        {
            SendToEventPort(Request(type, 9, bodyLength: 0)[..33]);
            SendToGeneralPort(Request(type, 9, bodyLength: 9));
        }

        Thread.Sleep(300);
        _heard.Clear();

        SendToEventPort(Request(DelayReq, 5150, bodyLength: 10));

        var answers = WaitFor(DelayResp, 1, "an answer after the damaged packets");
        Assert.Contains(answers, a => SequenceOf(a.Bytes) == 5150);
        WaitFor(FollowUp, 2, "sync traffic after the damaged packets");
    }

    [Fact]
    public void A_clock_that_was_closed_gives_its_ports_back()
    {
        var clock = new PtpClock(ClockId, new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, 0), PortOf(_speakerEvent), PortOf(_speakerGeneral));
        var eventPort = clock.LocalEventPort;
        var generalPort = clock.LocalGeneralPort;

        clock.Dispose();

        using var again = new PtpClock(ClockId, new IPEndPoint(IPAddress.Loopback, eventPort), new IPEndPoint(IPAddress.Loopback, generalPort), PortOf(_speakerEvent), PortOf(_speakerGeneral));
        Assert.Equal((eventPort, generalPort), (again.LocalEventPort, again.LocalGeneralPort));
    }

    [Fact]
    public void A_clock_that_cannot_have_its_second_port_does_not_keep_the_first()
    {
        // The general port is taken; the event port is free.
        using var taken = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var freePort = PortOf(probe);
        probe.Dispose();

        Assert.ThrowsAny<SocketException>(() => new PtpClock(ClockId, new IPEndPoint(IPAddress.Loopback, freePort), new IPEndPoint(IPAddress.Loopback, PortOf(taken)), 1, 2));

        using var free = new UdpClient(new IPEndPoint(IPAddress.Loopback, freePort));   // throws when the failed clock still holds it
    }
}
