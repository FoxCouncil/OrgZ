// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using OrgZ.Services.AudioOutput;
using OrgZ.Services.AudioVisualization;

namespace OrgZ.Tests;

/// <summary>
/// The whole sound path as the app wires it: a real WAV file, decoded by the real ffmpeg
/// program, played by the engine into the bus, with the audio tap listening. The tests read
/// what reached an output that records it, and what the tap tells the meter. They run where
/// an ffmpeg program is found.
/// </summary>
public sealed class AudioTapTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "OrgZ-AudioTap-" + Guid.NewGuid().ToString("N"));

    public AudioTapTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose() => TestTemp.Delete(_folder);

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static void NeedsFfmpeg() => Skip.IfNot(FfmpegSource.IsAvailable, "No ffmpeg program on this system: not in the tools folder of the test host and not on the path.");

    /// <summary>An output that keeps what it is given.</summary>
    private sealed class RecordingSink : IAudioSink
    {
        private readonly object _gate = new();
        private readonly MemoryStream _pcm = new();
        private int _pauses;
        private int _resumes;
        private int _flushes;
        private int _drains;

        public List<AudioFormat> Formats { get; } = [];

        public string Id => "recording";
        public string DisplayName => "Recording";
        public AudioFormat? CurrentFormat { get; private set; }
        public float Volume { get; set; } = 1f;
        public bool IsMuted { get; set; }
        public bool IsOpen => CurrentFormat.HasValue;

        /// <summary>
        /// A real output holds the decoder to real time, because its write waits for the
        /// hardware. This one returns at once, so it says it is no clock and the bus keeps time.
        /// </summary>
        public bool ProvidesClock => false;

        public int Pauses => Volatile.Read(ref _pauses);
        public int Resumes => Volatile.Read(ref _resumes);
        public int Flushes => Volatile.Read(ref _flushes);
        public int Drains => Volatile.Read(ref _drains);

        public long Length
        {
            get
            {
                lock (_gate)
                {
                    return _pcm.Length;
                }
            }
        }

        public byte[] Pcm()
        {
            lock (_gate)
            {
                return _pcm.ToArray();
            }
        }

        public void Open(AudioFormat format)
        {
            lock (_gate)
            {
                CurrentFormat = format;
                Formats.Add(format);
            }
        }

        public void Close() => CurrentFormat = null;

        public void Write(ReadOnlySpan<byte> pcm)
        {
            lock (_gate)
            {
                _pcm.Write(pcm);
            }
        }

        public void Pause() => Interlocked.Increment(ref _pauses);
        public void Resume() => Interlocked.Increment(ref _resumes);
        public void Flush() => Interlocked.Increment(ref _flushes);
        public void Drain() => Interlocked.Increment(ref _drains);

        public void Dispose() => Close();
    }

    /// <summary>
    /// Writes a 16-bit stereo WAV: a 1 kHz tone at half scale on the left, silence on the
    /// right. Returns the sound as it must reach an output: each sample of the file in the
    /// top 16 bits of a 32-bit sample.
    /// </summary>
    private byte[] ToneWav(string name, int rate, double seconds, out string path)
    {
        var frames = (int)(rate * seconds);
        var pcm = new byte[frames * 4];
        var expected = new byte[frames * 8];
        for (var frame = 0; frame < frames; frame++)
        {
            var left = (short)(Math.Sin(2 * Math.PI * 1000 * frame / rate) * 16384);
            BitConverter.TryWriteBytes(pcm.AsSpan(frame * 4, 2), left);
            BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(frame * 8), left << 16);
        }

        path = Path.Combine(_folder, name + ".wav");
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var w = new BinaryWriter(fs);
        w.Write("RIFF"u8.ToArray());
        w.Write(36 + pcm.Length);
        w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray());
        w.Write(16);
        w.Write((short)1);
        w.Write((short)2);
        w.Write(rate);
        w.Write(rate * 4);
        w.Write((short)4);
        w.Write((short)16);
        w.Write("data"u8.ToArray());
        w.Write(pcm.Length);
        w.Write(pcm);
        return expected;
    }

    /// <summary>The engine, the tap, a bus and one recording output, wired as the app wires them.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly ManualResetEventSlim _ended = new();
        private int _starts;

        public AudioSinkBus Bus { get; } = new();
        public AudioTap Tap { get; }
        public PcmPlaybackEngine Engine { get; }
        public RecordingSink Sink { get; } = new();
        public List<string> Errors { get; } = [];

        public int Starts => Volatile.Read(ref _starts);

        public Rig()
        {
            Tap = new AudioTap(Bus);
            Tap.AudioStarted += () => Interlocked.Increment(ref _starts);
            Bus.Add(Sink);
            Engine = new PcmPlaybackEngine(Bus, Tap);
            Engine.EndReached += _ => _ended.Set();
            Engine.EncounteredError += (_, message) =>
            {
                lock (Errors)
                {
                    Errors.Add(message);
                }
                _ended.Set();
            };
        }

        public void Start(string path)
        {
            _ended.Reset();
            Engine.Play(FfmpegSource.ForFile(path));
        }

        public void WaitForEnd()
        {
            Assert.True(_ended.Wait(Limit), "The file did not play to its end");
            lock (Errors)
            {
                Assert.Empty(Errors);
            }
        }

        public void Dispose()
        {
            Engine.Dispose();
            Tap.Dispose();
            Bus.Dispose();
            _ended.Dispose();
        }
    }

    private static void WaitUntil(Func<bool> done, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed < Limit, "Timed out waiting for " + what);
            Thread.Sleep(10);
        }
    }

    // ── A file through the decoder and the engine ─────────────

    [SkippableTheory]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(96000)]
    public void A_file_reaches_the_outputs_at_its_own_sample_rate_and_sample_for_sample(int rate)
    {
        NeedsFfmpeg();
        var file = ToneWav("tone", rate, seconds: 1.0, out var path);
        using var rig = new Rig();

        rig.Start(path);
        rig.WaitForEnd();

        var format = rig.Sink.Formats[^1];
        Assert.Equal((rate, 2, 32), (format.SampleRate, format.Channels, format.BitsPerSample));

        var heard = rig.Sink.Pcm();
        Assert.Equal(file.Length, heard.Length);
        Assert.True(file.AsSpan().SequenceEqual(heard), "The samples that reached the output are not the samples of the file");
        Assert.Equal(1, rig.Sink.Drains);
    }

    [SkippableFact]
    public void The_start_of_sound_is_announced_once_for_each_playback()
    {
        NeedsFfmpeg();
        ToneWav("tone", 44100, seconds: 0.5, out var path);
        using var rig = new Rig();

        rig.Start(path);
        rig.WaitForEnd();
        var afterFirst = rig.Starts;

        rig.Start(path);
        WaitUntil(() => rig.Starts > afterFirst, "the second start");
        rig.WaitForEnd();

        Assert.Equal(1, afterFirst);
        Assert.Equal(2, rig.Starts);
    }

    [SkippableFact]
    public void The_meter_shows_the_channel_that_has_sound_and_falls_to_zero_at_the_end()
    {
        NeedsFfmpeg();
        ToneWav("tone", 44100, seconds: 2.0, out var path);
        using var rig = new Rig();
        var left = new float[rig.Tap.BandCount];
        var right = new float[rig.Tap.BandCount];
        float loudestLeft = 0, loudestRight = 0;

        rig.Start(path);
        WaitUntil(() => rig.Starts == 1, "sound");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(1.2))
        {
            rig.Tap.CopyBandLevelsStereo(left, right);
            loudestLeft = Math.Max(loudestLeft, left.Max());
            loudestRight = Math.Max(loudestRight, right.Max());
            Thread.Sleep(15);
        }

        rig.WaitForEnd();
        Thread.Sleep(100);   // past the meter's shared 14 ms snapshot
        rig.Tap.CopyBandLevelsStereo(left, right);

        Assert.True(loudestLeft > 0.01f, $"The left meter never moved (peak {loudestLeft})");
        Assert.True(loudestRight < loudestLeft / 20, $"The silent right channel shows {loudestRight} against {loudestLeft} on the left");
        Assert.Equal(0f, left.Max());
        Assert.False(rig.Tap.IsActive);
    }

    [SkippableFact]
    public void The_meter_falls_to_zero_while_the_sound_is_paused()
    {
        NeedsFfmpeg();
        ToneWav("tone", 44100, seconds: 3.0, out var path);
        using var rig = new Rig();
        var left = new float[rig.Tap.BandCount];
        var right = new float[rig.Tap.BandCount];

        rig.Start(path);
        WaitUntil(() =>
        {
            rig.Tap.CopyBandLevelsStereo(left, right);
            return left.Max() > 0.01f;
        }, "the meter to move");

        rig.Engine.Pause();
        Assert.False(rig.Tap.IsActive);

        // The meter is told zero at the pause; a buffer that was on its way can move it once more.
        Thread.Sleep(300);
        rig.Tap.CopyBandLevelsStereo(left, right);
        Thread.Sleep(100);
        rig.Tap.CopyBandLevelsStereo(left, right);

        Assert.Equal(0f, left.Max());
    }

    [SkippableFact]
    public void Pause_and_resume_reach_the_outputs_and_no_sample_is_lost()
    {
        NeedsFfmpeg();
        var file = ToneWav("tone", 44100, seconds: 2.0, out var path);
        using var rig = new Rig();

        rig.Start(path);
        WaitUntil(() => rig.Starts == 1, "sound");

        rig.Engine.Pause();
        WaitUntil(() => rig.Sink.Pauses == 1, "the pause at the output");
        Assert.False(rig.Tap.IsActive);

        rig.Engine.Resume();
        WaitUntil(() => rig.Sink.Resumes == 1, "the resume at the output");
        rig.WaitForEnd();

        Assert.Equal(1, rig.Sink.Pauses);
        Assert.Equal(1, rig.Sink.Resumes);
        Assert.True(file.AsSpan().SequenceEqual(rig.Sink.Pcm()), "A pause changed the samples that reached the output");
    }

    [SkippableFact]
    public void A_seek_drops_what_the_outputs_had_queued_and_goes_on_at_the_sample_of_the_new_position()
    {
        NeedsFfmpeg();
        var file = ToneWav("tone", 44100, seconds: 4.0, out var path);
        using var rig = new Rig();

        rig.Start(path);
        WaitUntil(() => rig.Starts == 1, "sound");
        var before = rig.Sink.Flushes;
        var heardBefore = rig.Sink.Length;

        rig.Engine.SeekMs(3000);

        Assert.True(rig.Sink.Flushes > before, "the outputs were not emptied at the seek");
        rig.WaitForEnd();

        // The last second of the file follows what was heard before the seek: the second
        // and third seconds were jumped over.
        var heard = rig.Sink.Pcm();
        var lastSecond = file.AsSpan(44100 * 3 * 8);
        Assert.True(heard.Length >= lastSecond.Length, $"{heard.Length} bytes reached the output; the last second alone is {lastSecond.Length}");
        Assert.True(lastSecond.SequenceEqual(heard.AsSpan(heard.Length - lastSecond.Length)), "The sound after the seek is not the last second of the file");
        Assert.True(heard.Length - lastSecond.Length <= heardBefore + (44100 * 8 / 2), "Sound of the old position reached the output after the seek");
    }

    // ── The tap by itself ─────────────────────────────────────

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public void Sound_is_announced_once_and_handed_to_the_visualizers_at_full_scale(int bits)
    {
        using var bus = new AudioSinkBus();
        var sink = new RecordingSink();
        bus.Add(sink);
        using var tap = new AudioTap(bus);
        var starts = 0;
        var frames = new List<(int Rate, int Channels, float[] Samples)>();
        tap.AudioStarted += () => starts++;
        tap.RawFrameAvailable += frame => frames.Add((frame.SampleRate, frame.Channels, frame.Samples.ToArray()));

        // One stereo frame: the lowest value on the left, half scale on the right.
        var pcm = bits == 16
            ? [.. BitConverter.GetBytes(short.MinValue), .. BitConverter.GetBytes((short)16384)]
            : (byte[])[.. BitConverter.GetBytes(int.MinValue), .. BitConverter.GetBytes(1 << 30)];

        // As the engine does it: the outputs get the format, then the tap is told of the session.
        var format = new AudioFormat { SampleRate = 96000, Channels = 2, BitsPerSample = bits, Encoding = AudioSampleEncoding.PcmSigned };
        bus.SetFormat(format);
        tap.BeginSession(format);
        tap.OnAudio(pcm, pts: 0);
        tap.OnAudio(pcm, pts: 10);
        bus.DrainAll();   // hands on whatever the bus was still collecting

        Assert.Equal(1, starts);
        Assert.True(tap.IsActive);
        Assert.Equal(2, frames.Count);
        Assert.Equal((96000, 2), (frames[0].Rate, frames[0].Channels));
        Assert.Equal([-1f, 0.5f], frames[0].Samples);

        // The engine writes to the outputs itself; the tap must not write the sound a second time.
        Assert.Equal(0, sink.Length);

        tap.EndSession();
        Assert.False(tap.IsActive);
    }

    [Fact]
    public void A_buffer_that_arrives_after_the_pause_does_not_move_the_meter_and_one_after_the_resume_does()
    {
        using var bus = new AudioSinkBus();
        using var tap = new AudioTap(bus);
        var left = new float[tap.BandCount];
        var right = new float[tap.BandCount];

        // A tenth of a second of a loud 1 kHz tone on both sides.
        var pcm = new byte[4410 * 4];
        for (var frame = 0; frame < 4410; frame++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * 1000 * frame / 44100) * 16384);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(frame * 4), value);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan((frame * 4) + 2), value);
        }

        tap.BeginSession(AudioFormat.CdDaStereo16);
        tap.SetPaused(true);
        tap.OnAudio(pcm, pts: 0);
        Thread.Sleep(250);   // the meter is fed by a timer, at the speed the sound plays
        tap.CopyBandLevelsStereo(left, right);

        Assert.Equal(0f, left.Max());
        Assert.False(tap.IsActive);

        tap.SetPaused(false);
        tap.OnAudio(pcm, pts: 0);
        WaitUntil(() =>
        {
            tap.CopyBandLevelsStereo(left, right);
            return left.Max() > 0.01f;
        }, "the meter to move after the resume");
    }

    [Fact]
    public void A_tap_that_was_closed_takes_no_new_session()
    {
        using var bus = new AudioSinkBus();
        var tap = new AudioTap(bus);
        tap.Dispose();

        // The app closes the tap at exit while the engine can still be ending a playback.
        tap.BeginSession(AudioFormat.CdDaStereo16);
        tap.EndSession();

        Assert.False(tap.IsActive);
    }
}
