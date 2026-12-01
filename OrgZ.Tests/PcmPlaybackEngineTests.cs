// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using System.Diagnostics;
using OrgZ.Services.AudioOutput;
using OrgZ.Services.AudioVisualization;

namespace OrgZ.Tests;

/// <summary>
/// The playback engine: the pump between a source of PCM and the audio bus. The source here
/// is made by the test, and each of its frames holds its own number, so a test can say which
/// frames reached the output, in which order, and how many times. The bus and the tap are the
/// real ones; the output keeps what it is given and is not a clock, so the bus keeps real time.
/// </summary>
public sealed class PcmPlaybackEngineTests : IDisposable
{
    private const int Rate = 8000;

    private static readonly AudioFormat Format = new() { SampleRate = Rate, Channels = 2, BitsPerSample = 32, Encoding = AudioSampleEncoding.PcmSigned };

    /// <summary>An output that keeps every frame number, and starts its list again at a flush.</summary>
    private sealed class FrameSink : IAudioSink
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

        public void Open(AudioFormat format) => CurrentFormat = format;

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

    /// <summary>A sound of a number of frames. Frame n holds n on the left and -n on the right.</summary>
    private sealed class NumberedSource(int frames) : PlaybackSource
    {
        public int Opens;
        public int Closes;
        public bool Live;
        public TimeSpan OpenDelay;
        public string? OpenFailure;
        public int FailAtFrame = -1;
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

        public override string Describe() => $"numbered sound of {frames} frames";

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

            return new Reader(this, (int)(startMs * Rate / 1000), frames);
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
                : PcmPlaybackEngineTests.Format;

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

                        BinaryPrimitives.WriteInt32LittleEndian(_frame, _next);
                        BinaryPrimitives.WriteInt32LittleEndian(_frame.AsSpan(4), -_next);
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

    private readonly AudioSinkBus _bus = new();
    private readonly AudioTap _tap;
    private readonly FrameSink _sink = new();
    private readonly PcmPlaybackEngine _engine;
    private int _ends;
    private readonly List<PlaybackSource> _ended = [];
    private readonly List<string> _errors = [];
    private readonly List<long> _times = [];

    public PcmPlaybackEngineTests()
    {
        _tap = new AudioTap(_bus);
        _bus.Add(_sink);
        _engine = new PcmPlaybackEngine(_bus, _tap);
        _engine.EndReached += source =>
        {
            lock (_ended)
            {
                _ended.Add(source);
            }
            Interlocked.Increment(ref _ends);
        };
        _engine.EncounteredError += (_, message) =>
        {
            lock (_errors)
            {
                _errors.Add(message);
            }
        };
        _engine.TimeChanged += (_, ms) =>
        {
            lock (_times)
            {
                _times.Add(ms);
            }
        };
    }

    public void Dispose()
    {
        _engine.Dispose();
        _tap.Dispose();
        _bus.Dispose();
    }

    private static void WaitFor(Func<bool> condition, string what, double seconds = 10)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed.TotalSeconds < seconds, $"waited {seconds} s for {what}");
            Thread.Sleep(5);
        }
    }

    private List<string> Errors()
    {
        lock (_errors)
        {
            return [.. _errors];
        }
    }

    // ── From the first frame to the last ──────────────────────

    [Fact]
    public void Every_frame_of_a_sound_reaches_the_output_once_and_in_order()
    {
        var source = new NumberedSource(Rate);   // one second

        _engine.Play(source);
        WaitFor(() => Volatile.Read(ref _ends) == 1, "the end of the sound");

        Assert.Equal(Enumerable.Range(0, Rate).ToList(), _sink.Everything());
        Assert.Empty(Errors());
        Assert.False(_engine.IsActive);
        Assert.False(_engine.IsPlaying);
        Assert.Equal(1, source.Closes);
    }

    [Fact]
    public void A_sound_plays_at_the_speed_of_real_time()
    {
        var clock = Stopwatch.StartNew();
        _engine.Play(new NumberedSource(Rate * 2));   // two seconds
        WaitFor(() => Volatile.Read(ref _ends) == 1, "the end of the sound");

        Assert.InRange(clock.Elapsed.TotalSeconds, 1.7, 3.0);
    }

    [Fact]
    public void The_outputs_play_out_before_the_end_is_told_and_the_position_ends_at_the_length()
    {
        _engine.Play(new NumberedSource(Rate));
        WaitFor(() => Volatile.Read(ref _ends) == 1, "the end of the sound");

        Assert.Equal(1, _sink.Drains);
        Assert.Equal(1000, _engine.TimeMs);
        lock (_times)
        {
            Assert.Equal(1000, _times[^1]);
            Assert.Equal(_times.Order().ToList(), _times);
        }
    }

    [Fact]
    public void The_position_starts_where_the_sound_was_started()
    {
        var source = new NumberedSource(Rate * 4);

        _engine.Play(source, startMs: 3000);
        WaitFor(() => _sink.Frames().Count > 0, "the first sound");

        Assert.Equal(3 * Rate, _sink.Frames()[0]);
        Assert.InRange(_engine.TimeMs, 3000, 3600);
    }

    // ── Seek ──────────────────────────────────────────────────

    [Fact]
    public void After_a_seek_the_first_frame_at_the_output_is_the_frame_of_that_position()
    {
        var source = new NumberedSource(Rate * 30);
        _engine.Play(source);
        WaitFor(() => _sink.Frames().Count > Rate / 4, "a quarter of a second of sound");

        // Many seeks, each one in the middle of the pump's work: no frame of the place
        // before may reach the output after the output was emptied for the new place.
        for (var seek = 1; seek <= 12; seek++)
        {
            var ms = seek * 2000;
            _engine.SeekMs(ms);
            WaitFor(() => _sink.Frames().Count > 0, "sound after the seek");

            var frames = _sink.Frames();
            Assert.Equal(ms * Rate / 1000, frames[0]);
            Assert.Equal(Enumerable.Range(frames[0], frames.Count).ToList(), frames);
            Thread.Sleep(seek * 7 % 40);
        }

        Assert.InRange(_engine.TimeMs, 24000, 25000);
        Assert.Empty(Errors());
    }

    [Fact]
    public void A_seek_on_a_live_source_does_nothing()
    {
        var source = new NumberedSource(Rate * 10) { Live = true };
        _engine.Play(source);
        WaitFor(() => _sink.Frames().Count > 0, "the first sound");
        var flushes = _sink.Flushes;

        _engine.SeekMs(5000);
        Thread.Sleep(200);

        Assert.Equal(1, source.Opens);
        Assert.Equal(flushes, _sink.Flushes);
        Assert.True(_sink.Frames()[^1] < Rate * 2);
    }

    // ── Pause ─────────────────────────────────────────────────

    [Fact]
    public void A_pause_holds_the_sound_and_a_resume_goes_on_with_the_next_frame()
    {
        _engine.Play(new NumberedSource(Rate * 3));
        WaitFor(() => _sink.Everything().Count > Rate / 4, "a quarter of a second of sound");

        _engine.Pause();
        Assert.True(_engine.IsPaused);
        Assert.True(_engine.IsActive);
        Assert.False(_engine.IsPlaying);
        Thread.Sleep(150);   // a write that was on its way lands
        var held = _sink.Everything().Count;
        var position = _engine.TimeMs;
        Thread.Sleep(600);

        Assert.Equal(held, _sink.Everything().Count);
        Assert.Equal(position, _engine.TimeMs);
        Assert.Equal(1, _sink.Pauses);

        _engine.Resume();
        WaitFor(() => Volatile.Read(ref _ends) == 1, "the end of the sound");

        Assert.Equal(1, _sink.Resumes);
        Assert.Equal(Enumerable.Range(0, Rate * 3).ToList(), _sink.Everything());
    }

    [Fact]
    public void A_seek_while_paused_stays_paused_and_a_resume_starts_at_the_new_position()
    {
        var source = new NumberedSource(Rate * 20);
        _engine.Play(source);
        WaitFor(() => _sink.Frames().Count > 0, "the first sound");
        _engine.Pause();

        _engine.SeekMs(10000);
        Thread.Sleep(500);

        Assert.True(_engine.IsPaused);
        Assert.Empty(_sink.Frames());
        Assert.Equal(10000, _engine.TimeMs);

        _engine.Resume();
        WaitFor(() => _sink.Frames().Count > 0, "sound after the resume");

        Assert.Equal(10 * Rate, _sink.Frames()[0]);
    }

    // ── Stop, and one sound after another ─────────────────────

    [Fact]
    public void A_stop_ends_the_sound_at_once_and_tells_no_end()
    {
        var source = new NumberedSource(Rate * 10);
        _engine.Play(source);
        WaitFor(() => _sink.Everything().Count > 0, "the first sound");

        _engine.Stop();
        var after = _sink.Everything().Count;
        Thread.Sleep(400);

        Assert.Equal(after, _sink.Everything().Count);
        Assert.Empty(_sink.Frames());
        Assert.Equal(0, Volatile.Read(ref _ends));
        Assert.False(_engine.IsActive);
        Assert.Equal(1, source.Closes);
        Assert.Empty(Errors());
    }

    [Fact]
    public void A_second_sound_takes_the_place_of_the_first()
    {
        var first = new NumberedSource(Rate * 10);
        var second = new NumberedSource(Rate / 2);
        _engine.Play(first);
        WaitFor(() => _sink.Frames().Count > 0, "the first sound");

        _engine.Play(second, startMs: 250);
        WaitFor(() => Volatile.Read(ref _ends) == 1, "the end of the second sound");

        // What is at the output since the change is the second sound only, from its start position.
        Assert.Equal(Enumerable.Range(Rate / 4, Rate / 4).ToList(), _sink.Frames());
        Assert.Equal(1, first.Closes);
        Assert.Equal(1, Volatile.Read(ref _ends));
    }

    [Fact]
    public void A_sound_can_be_played_after_one_has_ended_and_each_end_names_its_sound()
    {
        var first = new NumberedSource(Rate / 4);
        var second = new NumberedSource(Rate / 4);

        _engine.Play(first);
        WaitFor(() => Volatile.Read(ref _ends) == 1, "the first end");

        _engine.Play(second);
        WaitFor(() => Volatile.Read(ref _ends) == 2, "the second end");

        Assert.Equal(Enumerable.Range(0, Rate / 4).ToList(), _sink.Frames());
        lock (_ended)
        {
            Assert.Equal([first, second], _ended);
        }
    }

    [Fact]
    public void An_error_names_the_sound_it_is_of()
    {
        var named = new List<PlaybackSource>();
        _engine.EncounteredError += (source, _) =>
        {
            lock (named)
            {
                named.Add(source);
            }
        };

        var broken = new NumberedSource(Rate) { OpenFailure = "no disc in the drive" };
        _engine.Play(broken);
        WaitFor(() =>
        {
            lock (named)
            {
                return named.Count == 1;
            }
        }, "the error");

        lock (named)
        {
            Assert.Equal([broken], named);
        }
    }

    // ── How a sound is to sound ───────────────────────────────

    private static readonly TrackSound Doubled = new(Normalization: 2f);
    private static readonly TrackSound Tripled = new(Normalization: 3f);

    [Fact]
    public void A_sound_plays_the_way_it_was_started_and_the_next_one_started_does_not()
    {
        _engine.Play(new NumberedSource(Rate / 2), sound: Doubled);
        WaitFor(() => Volatile.Read(ref _ends) == 1, "the end of the first sound");
        Assert.Equal(Enumerable.Range(0, Rate / 2).Select(frame => frame * 2).ToList(), _sink.Frames());

        _engine.Play(new NumberedSource(Rate / 2));
        WaitFor(() => Volatile.Read(ref _ends) == 2, "the end of the second sound");
        Assert.Equal(Enumerable.Range(0, Rate / 2).ToList(), _sink.Frames());
    }

    [Fact]
    public void A_change_of_how_a_sound_sounds_reaches_that_sound_only()
    {
        var source = new NumberedSource(Rate * 2);
        _engine.Play(source);
        WaitFor(() => _sink.Frames().Count > Rate / 4, "a quarter of a second of sound");

        _engine.SetSound(new NumberedSource(Rate), Tripled);   // a source that does not play
        var atChange = _sink.Frames().Count;
        WaitFor(() => _sink.Frames().Count > atChange + (Rate / 4), "more sound");
        var untouched = _sink.Frames();
        Assert.Equal(Enumerable.Range(0, untouched.Count).ToList(), untouched);

        _engine.SetSound(source, Doubled);
        WaitFor(() => Volatile.Read(ref _ends) == 1, "the end of the sound");
        Assert.Equal((Rate * 2 - 1) * 2, _sink.Frames()[^1]);
    }

    // ── A source that fails ───────────────────────────────────

    [Fact]
    public void A_source_that_cannot_be_opened_is_told_as_an_error_with_its_reason()
    {
        _engine.Play(new NumberedSource(Rate) { OpenFailure = "no disc in the drive" });
        WaitFor(() => Errors().Count == 1, "the error");

        Assert.Equal(["no disc in the drive"], Errors());
        Assert.Equal(0, Volatile.Read(ref _ends));
        Assert.False(_engine.IsActive);
        Assert.Empty(_sink.Everything());
    }

    [Fact]
    public void A_source_that_breaks_off_is_told_as_an_error_and_not_as_the_end()
    {
        var source = new NumberedSource(Rate * 5) { FailAtFrame = Rate / 2 };
        _engine.Play(source);
        WaitFor(() => Errors().Count == 1, "the error");

        Assert.Equal(["the sound broke off"], Errors());
        Assert.Equal(0, Volatile.Read(ref _ends));
        Assert.False(_engine.IsActive);
        Assert.Equal(1, source.Closes);

        // What came before the break was played.
        Assert.Equal(Rate / 2, _sink.Everything()[^1] + 1);
    }

    [Fact]
    public void A_stop_while_the_source_is_still_opening_gives_no_sound_and_closes_it()
    {
        var source = new NumberedSource(Rate * 5) { OpenDelay = TimeSpan.FromMilliseconds(700) };
        _engine.Play(source);
        Thread.Sleep(100);

        _engine.Stop();
        WaitFor(() => source.Closes == 1, "the source to be closed");
        Thread.Sleep(300);

        Assert.Empty(_sink.Everything());
        Assert.Empty(Errors());
        Assert.False(_engine.IsActive);
    }

    // ── What the source tells late: its format, its length ────

    [Fact]
    public void A_source_that_knows_its_format_at_its_first_sound_plays_whole()
    {
        var source = new NumberedSource(Rate / 2) { FormatAfterFirstRead = true };

        _engine.Play(source);
        WaitFor(() => Volatile.Read(ref _ends) == 1, "the end of the sound");

        Assert.Empty(Errors());
        Assert.Equal(Enumerable.Range(0, Rate / 2).ToList(), _sink.Everything());
        Assert.Equal(Format, _sink.CurrentFormat);
    }

    [Fact]
    public void A_source_that_gives_no_sound_leaves_the_outputs_as_they_were()
    {
        _engine.Play(new NumberedSource(Rate) { FailAtFrame = 0, FormatAfterFirstRead = true });
        WaitFor(() => Errors().Count == 1, "the error");

        Assert.Equal(["the sound broke off"], Errors());
        Assert.Null(_sink.CurrentFormat);
        Assert.False(_tap.IsActive);
    }

    [Fact]
    public void The_length_of_the_sound_is_told_once_at_the_start_and_once_after_a_seek()
    {
        var told = new List<(long Ms, bool Estimate)>();
        _engine.DurationKnown += (_, ms, estimate) =>
        {
            lock (told)
            {
                told.Add((ms, estimate));
            }
        };

        _engine.Play(new NumberedSource(Rate * 10) { Duration = 10_000, DurationIsEstimate = true });
        WaitFor(() => _sink.Frames().Count > Rate / 4, "a quarter of a second of sound");
        lock (told)
        {
            Assert.Equal([(10_000L, true)], told);
        }

        _engine.SeekMs(5000);
        WaitFor(() => _sink.Frames().Count > Rate / 4, "sound after the seek");
        lock (told)
        {
            Assert.Equal([(10_000L, true), (10_000L, true)], told);
        }
    }

    [Fact]
    public void A_source_with_no_length_tells_none()
    {
        var told = 0;
        _engine.DurationKnown += (_, _, _) => Interlocked.Increment(ref told);

        _engine.Play(new NumberedSource(Rate / 2));
        WaitFor(() => Volatile.Read(ref _ends) == 1, "the end of the sound");

        Assert.Equal(0, Volatile.Read(ref told));
    }

    [Fact]
    public void A_stop_while_the_source_waits_for_its_first_sound_comes_back_at_once_and_closes_it()
    {
        // A source that waits for a server that never answers.
        var source = new NumberedSource(Rate) { ReadGate = new ManualResetEventSlim() };
        _engine.Play(source);
        WaitFor(() => Volatile.Read(ref source.Opens) == 1, "the source to be opened");
        Thread.Sleep(100);

        var clock = Stopwatch.StartNew();
        _engine.Stop();

        Assert.True(clock.ElapsedMilliseconds < 1000, $"the stop took {clock.ElapsedMilliseconds} ms");
        Assert.Equal(1, source.Closes);
        Assert.Empty(_sink.Everything());
        Assert.Empty(Errors());
        Assert.False(_engine.IsActive);
    }

    [Fact]
    public void A_source_that_asks_for_read_ahead_plays_every_frame_once_and_in_order_and_seeks_exactly()
    {
        var source = new NumberedSource(Rate * 20) { ReadAhead = 1000 };
        _engine.Play(source);
        WaitFor(() => _sink.Frames().Count > Rate / 4, "a quarter of a second of sound");

        // The source was read about a second ahead of what the output has.
        var ahead = Volatile.Read(ref source.ReadUpTo) - _sink.Frames()[^1];
        Assert.InRange(ahead, Rate * 6 / 10, Rate * 15 / 10);

        // A seek drops what the store held.
        _engine.SeekMs(18_500);
        WaitFor(() => Volatile.Read(ref _ends) == 1, "the end of the sound");

        Assert.Equal(Enumerable.Range(Rate * 37 / 2, Rate * 3 / 2).ToList(), _sink.Frames());
        Assert.Equal(2, source.Closes);
        Assert.Empty(Errors());
    }

    [Fact]
    public void The_engine_says_whether_what_it_plays_has_positions()
    {
        Assert.False(_engine.CanSeek);

        _engine.Play(new NumberedSource(Rate * 5));
        Assert.True(_engine.CanSeek);

        _engine.Play(new NumberedSource(Rate * 5) { Live = true });
        Assert.False(_engine.CanSeek);

        _engine.Stop();
        Assert.False(_engine.CanSeek);
    }

    // ── The tap ───────────────────────────────────────────────

    [Fact]
    public void The_tap_hears_the_sound_and_says_once_that_it_started()
    {
        var started = 0;
        _tap.AudioStarted += () => Interlocked.Increment(ref started);

        _engine.Play(new NumberedSource(Rate));
        WaitFor(() => _tap.IsActive, "the tap to be active");
        WaitFor(() => Volatile.Read(ref _ends) == 1, "the end of the sound");

        Assert.Equal(1, Volatile.Read(ref started));
        Assert.False(_tap.IsActive);
    }
}
