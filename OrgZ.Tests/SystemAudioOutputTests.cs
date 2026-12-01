// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using OrgZ.Services.AudioOutput;
using OrgZ.Services.AudioOutput.Linux;
using OrgZ.Services.AudioOutput.MacOS;

namespace OrgZ.Tests;

/// <summary>
/// The output OrgZ plays through on each system (waveOut on Windows, Core Audio on macOS,
/// PulseAudio on Linux), opened for real on this computer's default device. Every test
/// plays silence, so nothing is heard. A computer with no output device (a build server)
/// skips them.
/// </summary>
[Collection(RealSocketCollection.Name)]   // one at a time: each test takes the device and measures time
public sealed class SystemAudioOutputTests
{
    private static readonly AudioFormat Cd = AudioFormat.CdDaStereo16;

    private static IAudioSinkProvider SystemProvider()
    {
        if (OperatingSystem.IsMacOS())
        {
            return new CoreAudioDeviceProvider();
        }

        if (OperatingSystem.IsLinux())
        {
            return new PulseAudioDeviceProvider();
        }

        // The Windows provider is compiled only into the Windows build, so no other system's build can name its type.
        var type = typeof(AudioSinkBus).Assembly.GetType("OrgZ.Services.AudioOutput.Windows.WaveOutDeviceProvider", throwOnError: true)!;
        return (IAudioSinkProvider)Activator.CreateInstance(type, nonPublic: true)!;
    }

    /// <summary>An output on this computer's default device, or a skip where there is no device.</summary>
    private static IAudioSink DefaultOutput()
    {
        Skip.If(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true", "A hosted build server has no sound hardware to play through.");

        var provider = SystemProvider();
        Skip.IfNot(provider.IsSupported, "This system's audio output is not available.");

        IReadOnlyList<AudioDeviceInfo> devices;
        try
        {
            devices = provider.EnumerateDevices();
        }
        catch (DllNotFoundException ex)
        {
            Skip.If(true, "This computer has no audio library: " + ex.Message);
            throw;
        }

        // macOS and Linux always list a "default" entry, with or without hardware behind it.
        // A device with a name of its own shows that the system's sound service answered.
        var real = OperatingSystem.IsWindows() ? devices.Count : devices.Count(d => d.DeviceId != "default");
        Skip.If(real == 0, "This computer has no audio output device.");
        return provider.CreateSink(devices.FirstOrDefault(d => d.IsDefault) ?? devices[0]);
    }

    /// <summary>Silence of a given length, written in 50 ms pieces as the bus writes it.</summary>
    private static void WriteSilence(IAudioSink sink, AudioFormat format, TimeSpan length)
    {
        var piece = new byte[format.BytesPerSecond / 20 / format.BytesPerFrame * format.BytesPerFrame];
        var pieces = (int)Math.Round(length.TotalMilliseconds / 50);
        for (var n = 0; n < pieces; n++)
        {
            sink.Write(piece);
        }
    }

    [SkippableFact]
    public void Three_seconds_of_sound_take_three_seconds_to_play()
    {
        using var sink = DefaultOutput();
        sink.Open(Cd);
        var length = TimeSpan.FromSeconds(3);
        var clock = Stopwatch.StartNew();

        WriteSilence(sink, Cd, length);
        var written = clock.Elapsed;
        var queue = sink.OutputLatency;
        sink.Drain();
        var played = clock.Elapsed;

        // The output is the clock of playback: with none, a track runs at many times its speed.
        // It takes sound ahead of the speaker only as far as its own queue (0.2 s on Windows,
        // 1.2 s on macOS), and it says how far.
        Assert.True(sink.ProvidesClock);
        Assert.False(sink.IsDeviceLost);
        Assert.InRange(queue.TotalMilliseconds, 1, 2000);
        Assert.True(written > length - queue - TimeSpan.FromMilliseconds(400), $"Three seconds of sound were taken in {written.TotalMilliseconds:0} ms by an output that reports a queue of {queue.TotalMilliseconds:0} ms: it does not hold the decoder back");
        Assert.InRange(played.TotalMilliseconds, 2800, 5000);
    }

    /// <summary>
    /// When one track follows another with no gap, nothing is drained, and what the output
    /// says it holds decides when the display goes to the next track. So it must say what a
    /// drain at that moment would have taken.
    /// </summary>
    [SkippableFact]
    public void What_the_output_says_it_holds_is_what_a_drain_takes()
    {
        using var sink = DefaultOutput();
        sink.Open(Cd);
        WriteSilence(sink, Cd, TimeSpan.FromSeconds(4));   // more than any output holds: its queue is full

        var held = sink.QueueDepth;
        var clock = Stopwatch.StartNew();
        sink.Drain();
        var took = clock.Elapsed;

        Assert.InRange(held.TotalMilliseconds, 20, 3000);
        Assert.True((held - took).Duration() < TimeSpan.FromMilliseconds(400), $"The output said it held {held.TotalMilliseconds:0} ms, and the drain took {took.TotalMilliseconds:0} ms");
    }

    [SkippableFact]
    public void A_sound_of_a_tenth_of_a_second_plays_out()
    {
        // An output can wait for a few pieces before it starts, so its start does not click.
        // A sound that ends before that many pieces came must still be played, not held for ever.
        using var sink = DefaultOutput();
        sink.Open(Cd);
        var clock = Stopwatch.StartNew();

        WriteSilence(sink, Cd, TimeSpan.FromMilliseconds(100));
        sink.Drain();

        Assert.InRange(clock.Elapsed.TotalMilliseconds, 60, 1500);
        Assert.False(sink.IsDeviceLost);
    }

    [SkippableFact]
    public void The_output_reports_the_format_it_was_opened_with_and_a_delay_that_is_not_zero()
    {
        using var sink = DefaultOutput();

        Assert.False(sink.IsOpen);
        sink.Open(Cd);
        WriteSilence(sink, Cd, TimeSpan.FromMilliseconds(300));

        Assert.True(sink.IsOpen);
        Assert.Equal(Cd, sink.CurrentFormat);
        Assert.InRange(sink.OutputLatency.TotalMilliseconds, 1, 2000);

        sink.Close();
        Assert.False(sink.IsOpen);
        Assert.Null(sink.CurrentFormat);
    }

    [SkippableTheory]
    [InlineData(48000, 16)]
    [InlineData(96000, 32)]
    [InlineData(192000, 32)]
    public void The_output_takes_sound_at_the_rates_OrgZ_plays(int rate, int bits)
    {
        using var sink = DefaultOutput();
        var format = new AudioFormat { SampleRate = rate, Channels = 2, BitsPerSample = bits, Encoding = AudioSampleEncoding.PcmSigned };
        var clock = Stopwatch.StartNew();

        sink.Open(format);
        WriteSilence(sink, format, TimeSpan.FromMilliseconds(500));
        sink.Drain();

        Assert.False(sink.IsDeviceLost);
        Assert.Equal(format, sink.CurrentFormat);
        Assert.InRange(clock.Elapsed.TotalMilliseconds, 400, 3000);
    }

    [SkippableFact]
    public void A_change_of_format_closes_the_output_and_opens_it_again()
    {
        using var sink = DefaultOutput();
        var hiRes = new AudioFormat { SampleRate = 96000, Channels = 2, BitsPerSample = 32, Encoding = AudioSampleEncoding.PcmSigned };

        // A 44.1 kHz track, a 96 kHz track, then a 44.1 kHz track again.
        foreach (var format in new[] { Cd, hiRes, Cd })
        {
            sink.Open(format);
            WriteSilence(sink, format, TimeSpan.FromMilliseconds(300));
            sink.Drain();
            Assert.Equal(format, sink.CurrentFormat);
            Assert.False(sink.IsDeviceLost);
            sink.Close();
        }
    }

    [SkippableFact]
    public void A_flush_drops_what_was_queued()
    {
        using var sink = DefaultOutput();
        sink.Open(Cd);
        WriteSilence(sink, Cd, TimeSpan.FromMilliseconds(400));   // the queue is full now

        var clock = Stopwatch.StartNew();
        sink.Flush();
        sink.Drain();

        // With the queue dropped there is nothing left to play out.
        Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(150), $"Flush and drain took {clock.Elapsed.TotalMilliseconds:0} ms: the queue was played, not dropped");
        Assert.False(sink.IsDeviceLost);

        // The output still plays after a flush.
        clock.Restart();
        WriteSilence(sink, Cd, TimeSpan.FromMilliseconds(500));
        sink.Drain();
        Assert.InRange(clock.Elapsed.TotalMilliseconds, 400, 3000);
    }

    [SkippableFact]
    public void A_pause_holds_the_queue_and_a_resume_plays_it()
    {
        using var sink = DefaultOutput();
        sink.Open(Cd);
        WriteSilence(sink, Cd, TimeSpan.FromMilliseconds(150));   // less than the queue holds, so the writes do not wait

        sink.Pause();
        Thread.Sleep(600);
        sink.Resume();
        var clock = Stopwatch.StartNew();
        sink.Drain();

        // The 150 ms were still queued after 600 ms of pause: some of them play after the resume.
        Assert.InRange(clock.Elapsed.TotalMilliseconds, 20, 1500);
        Assert.False(sink.IsDeviceLost);
    }

    [SkippableFact]
    public void After_a_pause_with_a_full_queue_all_of_it_still_plays()
    {
        using var sink = DefaultOutput();
        sink.Open(Cd);
        WriteSilence(sink, Cd, TimeSpan.FromSeconds(4));   // more than any output holds: its queue is full
        var held = sink.QueueDepth;

        sink.Pause();
        Thread.Sleep(600);
        sink.Resume();
        var clock = Stopwatch.StartNew();
        sink.Drain();

        Assert.InRange(held.TotalMilliseconds, 20, 3000);
        Assert.True((held - clock.Elapsed).Duration() < TimeSpan.FromMilliseconds(400), $"The output held {held.TotalMilliseconds:0} ms at the pause, and played {clock.Elapsed.TotalMilliseconds:0} ms after the resume");
        Assert.True(clock.Elapsed > held / 2, $"The output held {held.TotalMilliseconds:0} ms at the pause, and played only {clock.Elapsed.TotalMilliseconds:0} ms after the resume");
    }

    /// <summary>A buffer that was on its way when the pause came.</summary>
    [SkippableFact]
    public void A_sound_that_is_written_while_paused_plays_after_the_resume()
    {
        using var sink = DefaultOutput();
        sink.Open(Cd);
        WriteSilence(sink, Cd, TimeSpan.FromMilliseconds(200));
        sink.Drain();

        sink.Pause();
        WriteSilence(sink, Cd, TimeSpan.FromMilliseconds(150));
        Thread.Sleep(600);

        // The Linux output keeps the sound of a pause itself. All of it must be there: a
        // piece that went to the server by itself would play before what was kept.
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(150, sink.QueueDepth.TotalMilliseconds, 1.0);
        }

        sink.Resume();
        var clock = Stopwatch.StartNew();
        sink.Drain();

        Assert.InRange(clock.Elapsed.TotalMilliseconds, 60, 1500);
    }

    /// <summary>The end of a sound, or a stream that stalled: what has been played must not be played a second time.</summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_pause_after_all_sound_has_played_brings_none_of_it_back(bool drained)
    {
        using var sink = DefaultOutput();
        sink.Open(Cd);
        if (drained)
        {
            // Short: the pause comes sooner after the last write than a full queue takes to play.
            WriteSilence(sink, Cd, TimeSpan.FromMilliseconds(100));
            sink.Drain();
        }
        else
        {
            WriteSilence(sink, Cd, TimeSpan.FromSeconds(2));
            Thread.Sleep(sink.OutputLatency + TimeSpan.FromMilliseconds(800));
        }

        sink.Pause();

        // The Linux output keeps the sound of a pause itself, and must have kept none. The
        // sound server still reports a delay here: that of the device behind it, which
        // changes from one moment to the next. A time that is measured can miss that.
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(TimeSpan.Zero, sink.QueueDepth);
        }

        Thread.Sleep(100);
        sink.Resume();
        var clock = Stopwatch.StartNew();
        sink.Drain();

        Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(150), $"{clock.Elapsed.TotalMilliseconds:0} ms played after the resume, and all sound had played before the pause");
    }

    /// <summary>A stop while paused and then another track: the engine empties the outputs and writes, and there is no resume.</summary>
    [SkippableFact]
    public void After_a_pause_and_a_flush_new_sound_plays_with_no_resume()
    {
        using var sink = DefaultOutput();
        sink.Open(Cd);
        WriteSilence(sink, Cd, TimeSpan.FromMilliseconds(300));

        sink.Pause();
        sink.Flush();
        var clock = Stopwatch.StartNew();
        WriteSilence(sink, Cd, TimeSpan.FromSeconds(2));
        sink.Drain();

        Assert.InRange(clock.Elapsed.TotalMilliseconds, 1700, 3500);
    }

    [SkippableFact]
    public void A_volume_change_from_the_window_does_not_wait_for_the_sound_thread()
    {
        using var sink = DefaultOutput();
        sink.Open(Cd);
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                WriteSilence(sink, Cd, TimeSpan.FromMilliseconds(50));
            }
        });

        var slowest = TimeSpan.Zero;
        for (var step = 0; step <= 40; step++)
        {
            var clock = Stopwatch.StartNew();
            sink.Volume = step / 40f;
            sink.IsMuted = step % 2 == 0;
            slowest = clock.Elapsed > slowest ? clock.Elapsed : slowest;
            Thread.Sleep(10);
        }

        stop.Cancel();
        writer.Wait(TimeSpan.FromSeconds(5));

        Assert.True(slowest < TimeSpan.FromMilliseconds(100), $"A volume change waited {slowest.TotalMilliseconds:0} ms");
        Assert.Equal(1f, sink.Volume);
        Assert.False(sink.IsDeviceLost);
    }
}
