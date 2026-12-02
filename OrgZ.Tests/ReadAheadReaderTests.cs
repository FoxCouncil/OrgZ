// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using OrgZ.Services.AudioOutput;

namespace OrgZ.Tests;

/// <summary>
/// The store of sound that the playback engine keeps ahead of the output for a source that
/// can stall (a network, a disc drive). The inner reader here is made by the test: it gives
/// bytes that say their own position, as fast or as slowly as the test tells it to.
/// </summary>
public sealed class ReadAheadReaderTests
{
    // 8000 Hz, two channels, 32 bits: 64 bytes for a millisecond of sound.
    private const int BytesPerMs = 64;

    private static readonly AudioFormat Format = new() { SampleRate = 8000, Channels = 2, BitsPerSample = 32, Encoding = AudioSampleEncoding.PcmSigned };

    /// <summary>Gives a number of bytes; byte n holds n modulo 251. Speed, a stop, a break and a throw are the test's to set.</summary>
    private sealed class ScriptedReader(long totalBytes) : PcmReader
    {
        private long _given;
        private volatile bool _disposed;

        /// <summary>Bytes per read at most.</summary>
        public int Step = 4096;

        /// <summary>From this byte on, each read waits this long first (sound that comes as fast as it plays).</summary>
        public long SlowFrom = long.MaxValue;
        public TimeSpan SlowDelay;

        /// <summary>From this byte on, a read waits until <see cref="Go"/> is set.</summary>
        public long HoldFrom = long.MaxValue;
        public readonly ManualResetEventSlim Go = new();

        public long BreakAt = long.MaxValue;
        public long ThrowAt = long.MaxValue;
        private string? _failure;

        public long Given => Interlocked.Read(ref _given);
        public bool Disposed => _disposed;

        public override AudioFormat Format => ReadAheadReaderTests.Format;

        public override string? Failure => _failure;

        public override long? DurationMs => 4321;

        public override bool DurationIsEstimate => true;

        public override int Read(Span<byte> buffer)
        {
            var at = Interlocked.Read(ref _given);

            if (at >= HoldFrom)
            {
                while (!Go.IsSet)
                {
                    if (_disposed)
                    {
                        throw new ObjectDisposedException("reader");
                    }
                    Thread.Sleep(5);
                }
            }

            if (at >= SlowFrom)
            {
                Thread.Sleep(SlowDelay);
            }

            if (_disposed)
            {
                throw new ObjectDisposedException("reader");
            }

            if (at >= ThrowAt)
            {
                throw new IOException("the drive is gone");
            }

            if (at >= BreakAt)
            {
                _failure = "the sound broke off";
                return 0;
            }

            var count = (int)Math.Min(Math.Min(buffer.Length, Step), Math.Min(totalBytes, Math.Min(BreakAt, ThrowAt)) - at);
            for (var i = 0; i < count; i++)
            {
                buffer[i] = (byte)((at + i) % 251);
            }

            Interlocked.Add(ref _given, count);
            return count;
        }

        public override void Dispose() => _disposed = true;
    }

    private static byte[] Expected(long from, long count)
    {
        var bytes = new byte[count];
        for (var i = 0L; i < count; i++)
        {
            bytes[i] = (byte)((from + i) % 251);
        }
        return bytes;
    }

    private static byte[] ReadAll(PcmReader reader, int step = 3000)
    {
        using var all = new MemoryStream();
        var buffer = new byte[step];
        int read;
        while ((read = reader.Read(buffer)) > 0)
        {
            all.Write(buffer, 0, read);
        }
        return all.ToArray();
    }

    [Fact]
    public void Every_byte_comes_through_once_and_in_order()
    {
        const long total = 1000 * BytesPerMs;
        using var ahead = new ReadAheadReader(new ScriptedReader(total) { Step = 1777 }, capacityMs: 200, prerollMs: 50);

        Assert.Equal(Expected(0, total), ReadAll(ahead));
        Assert.Null(ahead.Failure);
    }

    [Fact]
    public void It_tells_the_format_and_the_length_of_the_inner_reader()
    {
        using var ahead = new ReadAheadReader(new ScriptedReader(100 * BytesPerMs), capacityMs: 200, prerollMs: 0);
        Assert.True(ahead.Read(new byte[64]) > 0);

        Assert.Equal(Format, ahead.Format);
        Assert.Equal(4321, ahead.DurationMs);
        Assert.True(ahead.DurationIsEstimate);
    }

    [Fact]
    public void It_reads_no_further_ahead_than_its_limit()
    {
        // Ten seconds of sound that is there at once, and a limit of one second.
        var inner = new ScriptedReader(10_000 * BytesPerMs);
        using var ahead = new ReadAheadReader(inner, capacityMs: 1000, prerollMs: 0);

        Thread.Sleep(400);
        var taken = inner.Given;
        Thread.Sleep(200);

        // The limit, and one block that was on its way when the limit was reached.
        Assert.InRange(taken, 1000 * BytesPerMs, (1000 * BytesPerMs) + (16 * 1024));
        Assert.Equal(taken, inner.Given);
        Assert.Equal(taken, ahead.HeldBytes);

        // Taking sound out makes room, and the reader goes on.
        var buffer = new byte[500 * BytesPerMs];
        Assert.Equal(buffer.Length, ahead.Read(buffer));
        Thread.Sleep(200);
        Assert.True(inner.Given > taken, "the inner reader was not read again after sound was taken out");
    }

    [Fact]
    public void Sound_that_is_there_at_once_starts_at_once()
    {
        using var ahead = new ReadAheadReader(new ScriptedReader(10_000 * BytesPerMs), capacityMs: 3000, prerollMs: 3000);

        var clock = Stopwatch.StartNew();
        Assert.True(ahead.Read(new byte[4096]) > 0);

        Assert.True(clock.ElapsedMilliseconds < 500, $"the first sound took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Sound_that_comes_too_slowly_to_fill_the_pre_roll_starts_when_the_pre_roll_time_has_passed()
    {
        // 50 ms of sound each 100 ms: to hold 800 ms of it would take 1.6 seconds and more.
        // The wait ends at 800 ms of time, with what is there.
        var inner = new ScriptedReader(60_000 * BytesPerMs) { Step = 50 * BytesPerMs, SlowFrom = 0, SlowDelay = TimeSpan.FromMilliseconds(100) };
        using var ahead = new ReadAheadReader(inner, capacityMs: 800, prerollMs: 800);

        var clock = Stopwatch.StartNew();
        Assert.True(ahead.Read(new byte[64]) > 0);
        var waited = clock.ElapsedMilliseconds;

        Assert.InRange(waited, 700, 1300);
        Assert.InRange(inner.Given, 150 * BytesPerMs, 600 * BytesPerMs);
    }

    [Fact]
    public void Sound_that_comes_as_fast_as_it_plays_is_not_given_before_the_pre_roll_is_there()
    {
        // 50 ms of sound each 5 ms: the pre-roll amount of 600 ms is there after about 60 ms, far
        // before the pre-roll time of 600 ms ends the wait. A slow build server that sleeps each
        // 5 ms for 30 still fills it in less than 400 ms, so the time limit cannot be what ended it.
        var inner = new ScriptedReader(60_000 * BytesPerMs) { Step = 50 * BytesPerMs, SlowFrom = 0, SlowDelay = TimeSpan.FromMilliseconds(5) };
        using var ahead = new ReadAheadReader(inner, capacityMs: 2000, prerollMs: 600);

        var clock = Stopwatch.StartNew();
        Assert.True(ahead.Read(new byte[64]) > 0);

        Assert.True(clock.ElapsedMilliseconds < 500, $"the first sound took {clock.ElapsedMilliseconds} ms: the wait went on to the time limit");
        Assert.True(inner.Given >= 600 * BytesPerMs, $"the first sound was given with {inner.Given / BytesPerMs} ms held");
    }

    [Fact]
    public void A_sound_shorter_than_the_pre_roll_is_given_when_it_has_ended()
    {
        const long total = 40 * BytesPerMs;
        using var ahead = new ReadAheadReader(new ScriptedReader(total), capacityMs: 5000, prerollMs: 5000);

        var clock = Stopwatch.StartNew();
        var all = ReadAll(ahead);

        Assert.Equal(Expected(0, total), all);
        Assert.True(clock.ElapsedMilliseconds < 1000, $"a short sound took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task When_the_store_runs_dry_it_fills_again_before_the_sound_goes_on()
    {
        // 300 ms of sound at once, then nothing until the test says go, then sound at the speed it plays.
        const long first = 300 * BytesPerMs;
        var inner = new ScriptedReader(60_000 * BytesPerMs) { Step = 50 * BytesPerMs, HoldFrom = first, SlowFrom = first, SlowDelay = TimeSpan.FromMilliseconds(50) };
        using var ahead = new ReadAheadReader(inner, capacityMs: 600, prerollMs: 600);

        var buffer = new byte[first];
        var got = 0;
        while (got < first)
        {
            got += ahead.Read(buffer.AsSpan(got));
        }
        Assert.Equal(Expected(0, first), buffer);

        // Dry now. The next read waits, and the pre-roll time counts from there. So does the
        // clock: one that started after the sleep would depend on how long the sleep was.
        var clock = Stopwatch.StartNew();
        var next = Task.Run(() => ahead.Read(new byte[64]));
        Thread.Sleep(200);
        Assert.False(next.IsCompleted, "a read came back with the store dry");

        inner.Go.Set();
        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(5)) > 0);

        // Not the first 50 ms that arrived: the store filled for the pre-roll time first.
        Assert.InRange(clock.ElapsedMilliseconds, 590, 1700);
    }

    [Fact]
    public void The_reason_a_sound_stopped_early_comes_through_after_the_sound_before_it()
    {
        const long good = 200 * BytesPerMs;
        using var ahead = new ReadAheadReader(new ScriptedReader(10_000 * BytesPerMs) { BreakAt = good }, capacityMs: 1000, prerollMs: 100);

        Assert.Equal(Expected(0, good), ReadAll(ahead));
        Assert.Equal("the sound broke off", ahead.Failure);
    }

    [Fact]
    public void A_read_that_throws_in_the_inner_reader_throws_here_after_the_sound_before_it()
    {
        const long good = 200 * BytesPerMs;
        using var ahead = new ReadAheadReader(new ScriptedReader(10_000 * BytesPerMs) { ThrowAt = good }, capacityMs: 1000, prerollMs: 100);

        var buffer = new byte[good];
        var got = 0;
        while (got < good)
        {
            got += ahead.Read(buffer.AsSpan(got));
        }
        Assert.Equal(Expected(0, good), buffer);

        var thrown = Assert.Throws<IOException>(() => ahead.Read(new byte[64]));
        Assert.Equal("the drive is gone", thrown.Message);
    }

    [Fact]
    public async Task Closing_it_closes_the_inner_reader_and_ends_a_read_that_waits()
    {
        var inner = new ScriptedReader(10_000 * BytesPerMs) { HoldFrom = 0 };
        var ahead = new ReadAheadReader(inner, capacityMs: 1000, prerollMs: 500);

        var waiting = Task.Run(() => ahead.Read(new byte[64]));
        Thread.Sleep(150);
        Assert.False(waiting.IsCompleted);

        var clock = Stopwatch.StartNew();
        ahead.Dispose();

        Assert.Equal(0, await waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(inner.Disposed);
        Assert.True(clock.ElapsedMilliseconds < 1500, $"closing took {clock.ElapsedMilliseconds} ms");
    }
}
