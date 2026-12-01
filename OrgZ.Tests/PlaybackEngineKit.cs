// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using System.Diagnostics;
using OrgZ.Services.AudioOutput;
using static OrgZ.Tests.EngineKit;

namespace OrgZ.Tests;

/// <summary>What the tests of the playback engine share: a sound whose frames hold their own numbers, and an output that keeps them.</summary>
internal static class EngineKit
{
    public const int Rate = 8000;

    public static readonly AudioFormat Format = new() { SampleRate = Rate, Channels = 2, BitsPerSample = 32, Encoding = AudioSampleEncoding.PcmSigned };

    public static void WaitFor(Func<bool> condition, string what, double seconds = 10)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed.TotalSeconds < seconds, $"waited {seconds} s for {what}");
            Thread.Sleep(5);
        }
    }
}

/// <summary>An output that keeps every frame number, and starts its list again at a flush.</summary>
internal sealed class FrameSink : IAudioSink
{
    private readonly object _gate = new();
    private readonly List<int> _frames = [];
    private readonly List<int> _everything = [];

    public string Id => "frames";
    public string DisplayName => "Frames";
    public AudioFormat? CurrentFormat { get; private set; }
    public float Volume { get; set; } = 1f;
    public bool IsMuted { get; set; }
    public bool IsOpen => CurrentFormat.HasValue;
    public bool ProvidesClock => false;

    /// <summary>How much sound the output says it holds. It holds none: the bus keeps real time.</summary>
    public TimeSpan Depth { get; set; }

    public TimeSpan QueueDepth => Depth;

    /// <summary>The formats it was opened in, in order.</summary>
    public List<AudioFormat> Opened { get; } = [];

    public int Flushes { get; private set; }
    public int Pauses { get; private set; }
    public int Resumes { get; private set; }
    public int Drains { get; private set; }

    /// <summary>The frames since the last flush.</summary>
    public List<int> Frames()
    {
        lock (_gate)
        {
            return [.. _frames];
        }
    }

    /// <summary>Every frame since the start, flushed or not.</summary>
    public List<int> Everything()
    {
        lock (_gate)
        {
            return [.. _everything];
        }
    }

    public void Open(AudioFormat format)
    {
        CurrentFormat = format;
        Opened.Add(format);
    }

    public void Close() => CurrentFormat = null;

    public void Write(ReadOnlySpan<byte> pcm)
    {
        lock (_gate)
        {
            for (var at = 0; at + 8 <= pcm.Length; at += 8)
            {
                var left = BinaryPrimitives.ReadInt32LittleEndian(pcm[at..]);
                var right = BinaryPrimitives.ReadInt32LittleEndian(pcm[(at + 4)..]);
                Assert.Equal(left, -right);
                _frames.Add(left);
                _everything.Add(left);
            }
        }
    }

    public void Pause() => Pauses++;

    public void Resume() => Resumes++;

    public void Flush()
    {
        lock (_gate)
        {
            Flushes++;
            _frames.Clear();
        }
    }

    public void Drain() => Drains++;

    public void Dispose() => Close();
}

/// <summary>A sound of a number of frames. Frame n holds First + n on the left and the same, negative, on the right.</summary>
internal sealed class NumberedSource(int frames) : PlaybackSource
{
    public string Name = "sound";
    public int First;
    public int SampleRate = Rate;
    public int OpenAhead = 10_000;

    public int Opens;
    public int Closes;
    public bool Live;
    public TimeSpan OpenDelay;
    public string? OpenFailure;
    public int FailAtFrame = -1;
    public int ThrowAtFrame = -1;
    public List<long> OpenedAt { get; } = [];

    /// <summary>The format is known only when the first sound was read, as for a decoder.</summary>
    public bool FormatAfterFirstRead;

    /// <summary>A read waits until this is set, as a source does that waits for a server.</summary>
    public ManualResetEventSlim? ReadGate;

    public long? Duration;
    public bool DurationIsEstimate;
    public int ReadAhead;

    /// <summary>The number of the frame the reader will give next: how far the source was read.</summary>
    public int ReadUpTo;

    public override bool CanSeek => !Live;

    public override int ReadAheadMs => ReadAhead;

    public override int OpenAheadMs => OpenAhead;

    public override string Describe() => $"{Name}, {frames} frames";

    public override PcmReader Open(long startMs)
    {
        Interlocked.Increment(ref Opens);
        lock (OpenedAt)
        {
            OpenedAt.Add(startMs);
        }

        if (OpenDelay > TimeSpan.Zero)
        {
            Thread.Sleep(OpenDelay);
        }

        if (OpenFailure is not null)
        {
            throw new InvalidOperationException(OpenFailure);
        }

        return new Reader(this, (int)(startMs * SampleRate / 1000), frames);
    }

    private sealed class Reader(NumberedSource owner, int first, int frames) : PcmReader
    {
        private int _next = first;
        private string? _failure;
        private volatile bool _closed;

        // The bytes of one frame that did not fit in the last read.
        private readonly byte[] _frame = new byte[8];
        private int _frameLeft;

        private volatile bool _gaveSound;

        public override AudioFormat Format => owner.FormatAfterFirstRead && !_gaveSound
            ? throw new InvalidOperationException("The format was read before the first sound.")
            : EngineKit.Format with { SampleRate = owner.SampleRate };

        public override string? Failure => _failure;

        public override long? DurationMs => owner.Duration;

        public override bool DurationIsEstimate => owner.DurationIsEstimate;

        public override int Read(Span<byte> buffer)
        {
            while (owner.ReadGate is { IsSet: false } && !_closed)
            {
                Thread.Sleep(5);
            }

            if (_closed)
            {
                throw new ObjectDisposedException("reader");
            }

            if (owner.ThrowAtFrame >= 0 && _next >= owner.ThrowAtFrame)
            {
                throw new IOException("the cable is out");
            }

            // A number of bytes per read that is not a whole number of frames, as a pipe
            // gives them: the engine must put whole frames together.
            var room = Math.Min(buffer.Length, 2661);
            var written = 0;

            while (written < room)
            {
                if (_frameLeft == 0)
                {
                    var last = owner.FailAtFrame >= 0 ? Math.Min(frames, owner.FailAtFrame) : frames;
                    if (_next >= last)
                    {
                        break;
                    }

                    BinaryPrimitives.WriteInt32LittleEndian(_frame, owner.First + _next);
                    BinaryPrimitives.WriteInt32LittleEndian(_frame.AsSpan(4), -(owner.First + _next));
                    _next++;
                    _frameLeft = 8;
                }

                var take = Math.Min(_frameLeft, room - written);
                _frame.AsSpan(8 - _frameLeft, take).CopyTo(buffer[written..]);
                _frameLeft -= take;
                written += take;
            }

            if (written == 0 && owner.FailAtFrame >= 0 && _next >= owner.FailAtFrame)
            {
                _failure = "the sound broke off";
            }

            _gaveSound |= written > 0;
            Volatile.Write(ref owner.ReadUpTo, _next);
            return written;
        }

        public override void Dispose()
        {
            if (!_closed)
            {
                _closed = true;
                Interlocked.Increment(ref owner.Closes);
            }
        }
    }
}
