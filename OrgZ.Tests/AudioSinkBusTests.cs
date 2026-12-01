// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.AudioOutput;

namespace OrgZ.Tests;

public class AudioSinkBusTests
{
    private sealed class FakeSink : IAudioSink
    {
        public List<byte[]> Writes { get; } = [];
        public bool IsDisposed { get; private set; }

        public FakeSink(string id, string name = "Fake")
        {
            Id = id;
            DisplayName = name;
        }

        public string Id { get; }
        public string DisplayName { get; }
        public AudioFormat? CurrentFormat { get; private set; }
        public float Volume { get; set; } = 1f;
        public bool IsMuted { get; set; }
        public bool IsOpen => CurrentFormat.HasValue;

        /// <summary>Set to play the part of a device that was unplugged while open.</summary>
        public bool DeviceLost { get; set; }
        public bool IsDeviceLost => DeviceLost;

        /// <summary>How much sound it says it holds. Null: it cannot say, and throws.</summary>
        public TimeSpan? Depth { get; set; } = TimeSpan.Zero;
        public TimeSpan QueueDepth => Depth ?? throw new InvalidOperationException("the sound server is gone");

        public int PauseCount { get; private set; }
        public int ResumeCount { get; private set; }
        public int FlushCount { get; private set; }
        public int DrainCount { get; private set; }
        public int OpenCount { get; private set; }
        public int CloseCount { get; private set; }

        public void Open(AudioFormat format) { CurrentFormat = format; OpenCount++; }
        public void Close() { CurrentFormat = null; CloseCount++; }

        /// <summary>Set to play the part of a network receiver whose goodbye is still on its way.</summary>
        public Task StillClosing { get; set; } = Task.CompletedTask;
        public Task PendingClose => StillClosing;
        public void Dispose() { IsDisposed = true; Close(); }

        public void Pause() => PauseCount++;
        public void Resume() => ResumeCount++;
        public void Flush() => FlushCount++;
        public void Drain() => DrainCount++;

        public void Write(ReadOnlySpan<byte> pcm)
        {
            Writes.Add(pcm.ToArray());
        }
    }

    /// <summary>Bytes needed to hit the bus aggregation target for CD-DA (44.1 kHz s16 stereo).</summary>
    private static int TargetBytes => AudioFormat.CdDaStereo16.BytesPerSecond * AudioSinkBus.AggregateTargetMs / 1000;

    private static byte[] PatternedPcm(int length)
    {
        var pcm = new byte[length];
        for (int i = 0; i < length; i++)
        {
            pcm[i] = (byte)(i & 0x7F);
        }
        return pcm;
    }

    /// <summary>
    /// With no open sink, nothing paces the engine's pump and a track decodes as
    /// fast as the disk can feed it - heard as playback racing at many times speed. The
    /// bus has to supply that clock itself.
    /// </summary>
    [Fact]
    public void Write_Paces_In_Real_Time_When_No_Sink_Is_Open()
    {
        using var bus = new AudioSinkBus();
        bus.SetFormat(AudioFormat.CdDaStereo16);

        // Half a second of CD audio, handed over as fast as the caller can push it.
        var halfSecond = AudioFormat.CdDaStereo16.BytesPerSecond / 2;
        var chunk = PatternedPcm(TargetBytes);
        var chunks = Math.Max(1, halfSecond / TargetBytes);

        var started = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < chunks; i++)
        {
            bus.Write(chunk);
        }
        started.Stop();

        // Generous floor: the point is that it takes ROUGHLY the audio's own duration
        // rather than returning instantly, not that the clock is sample-accurate.
        var expected = (double)(chunks * TargetBytes) / AudioFormat.CdDaStereo16.BytesPerSecond;
        Assert.True(started.Elapsed.TotalSeconds > expected * 0.7,
            $"expected ~{expected:0.00}s of pacing, took {started.Elapsed.TotalSeconds:0.00}s");
    }

    /// <summary>
    /// A pause is not lag. With no open sink, the time during which nothing was written must
    /// not count as time the audio is behind, or the track runs unpaced after the pause until
    /// it has "caught up".
    /// </summary>
    [Fact]
    public void Write_Paces_In_Real_Time_Again_After_A_Pause_With_No_Sink_Open()
    {
        using var bus = new AudioSinkBus();
        bus.SetFormat(AudioFormat.CdDaStereo16);

        var chunk = PatternedPcm(TargetBytes);
        var perHalfSecond = Math.Max(1, AudioFormat.CdDaStereo16.BytesPerSecond / 2 / TargetBytes);

        // A little audio, so the bus's own clock is running.
        for (var i = 0; i < perHalfSecond / 2; i++)
        {
            bus.Write(chunk);
        }

        // The person pauses: nothing reaches the bus for a second and a half.
        Thread.Sleep(1500);

        var resumed = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < perHalfSecond; i++)
        {
            bus.Write(chunk);
        }
        resumed.Stop();

        var expected = (double)(perHalfSecond * TargetBytes) / AudioFormat.CdDaStereo16.BytesPerSecond;
        Assert.True(resumed.Elapsed.TotalSeconds > expected * 0.7,
            $"expected ~{expected:0.00}s of pacing after the pause, took {resumed.Elapsed.TotalSeconds:0.00}s");
    }

    /// <summary>
    /// The bus's own clock counts bytes, and a byte is a different length of music in each
    /// format. Carried over a change of format, the count of a 96 kHz track read as far more
    /// music than had played, and the next track at 44.1 kHz was held for a second before its
    /// first sound. A change the other way read as "late" and was already handled.
    /// </summary>
    [Theory]
    [InlineData(96000, 32, 44100, 16)]
    [InlineData(96000, 32, 44100, 32)]
    [InlineData(44100, 32, 44100, 16)]
    [InlineData(44100, 16, 96000, 32)]
    public void Write_Paces_In_Real_Time_From_The_First_Buffer_After_A_Change_Of_Format_With_No_Sink_Open(int firstRate, int firstBits, int nextRate, int nextBits)
    {
        static AudioFormat Stereo(int rate, int bits) => new() { SampleRate = rate, Channels = 2, BitsPerSample = bits, Encoding = AudioSampleEncoding.PcmSigned };

        using var bus = new AudioSinkBus();

        // One second of the first track, at the speed it plays.
        var first = Stereo(firstRate, firstBits);
        bus.SetFormat(first);
        var chunk = new byte[first.BytesPerSecond / 20];
        for (var i = 0; i < 20; i++)
        {
            bus.Write(chunk);
        }

        // The next track, in another format: half a second of it.
        var next = Stereo(nextRate, nextBits);
        bus.SetFormat(next);
        chunk = new byte[next.BytesPerSecond / 20];

        var clock = System.Diagnostics.Stopwatch.StartNew();
        bus.Write(chunk);
        var firstBuffer = clock.Elapsed.TotalSeconds;
        for (var i = 1; i < 10; i++)
        {
            bus.Write(chunk);
        }
        var halfSecond = clock.Elapsed.TotalSeconds;

        Assert.True(firstBuffer < 0.3, $"the first buffer of the next track was held for {firstBuffer:0.00} s");
        Assert.InRange(halfSecond, 0.35, 0.9);
    }

    /// <summary>An open sink owns the clock - the bus must not add a second one on top.</summary>
    [Fact]
    public void Write_Does_Not_Pace_When_A_Sink_Is_Open()
    {
        using var bus = new AudioSinkBus();
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(new FakeSink("a"));

        var chunk = PatternedPcm(TargetBytes);
        var chunks = Math.Max(1, AudioFormat.CdDaStereo16.BytesPerSecond / TargetBytes);

        var started = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < chunks; i++)
        {
            bus.Write(chunk);
        }
        started.Stop();

        // A whole second of audio through a non-blocking sink should be near-instant.
        Assert.True(started.Elapsed.TotalSeconds < 0.25,
            $"a sink was open, so the bus should not have paced - took {started.Elapsed.TotalSeconds:0.00}s");
    }

    // ── A device that goes away while its sink is open ────────
    //
    // The sink still says it is open, and its writes return at once. If the bus keeps treating
    // it as the clock, the decoder runs free and the track plays at many times speed.

    private static double SecondsToWrite(AudioSinkBus bus, double audioSeconds)
    {
        var chunk = PatternedPcm(TargetBytes);
        var chunks = Math.Max(1, (int)(AudioFormat.CdDaStereo16.BytesPerSecond * audioSeconds) / TargetBytes);

        var started = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < chunks; i++)
        {
            bus.Write(chunk);
        }
        started.Stop();
        return started.Elapsed.TotalSeconds;
    }

    [Fact]
    public void Write_Paces_In_Real_Time_When_The_Only_Sinks_Device_Is_Lost()
    {
        using var bus = new AudioSinkBus();
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(new FakeSink("a") { DeviceLost = true });

        var took = SecondsToWrite(bus, audioSeconds: 0.5);

        Assert.True(took > 0.5 * 0.7, $"expected ~0.50s of pacing with the only output gone, took {took:0.00}s");
    }

    [Fact]
    public void A_Working_Sink_Stays_The_Clock_When_Another_Sinks_Device_Is_Lost()
    {
        using var bus = new AudioSinkBus();
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(new FakeSink("gone") { DeviceLost = true });
        bus.Add(new FakeSink("working"));

        var took = SecondsToWrite(bus, audioSeconds: 1.0);

        Assert.True(took < 0.25, $"a working sink was open, so the bus should not have paced - took {took:0.00}s");
    }

    [Fact]
    public void A_Lost_Device_Is_Reported_Once_With_The_Sink_It_Belongs_To()
    {
        using var bus = new AudioSinkBus();
        var failures = new List<SinkFailure>();
        bus.SinkFailed += (_, f) => failures.Add(f);
        bus.SetFormat(AudioFormat.CdDaStereo16);
        var sink = new FakeSink("a", "USB DAC");
        bus.Add(sink);

        bus.Write(PatternedPcm(TargetBytes));
        Assert.Empty(failures);

        sink.DeviceLost = true;
        for (var i = 0; i < 5; i++)
        {
            bus.Write(PatternedPcm(TargetBytes));
        }

        var failure = Assert.Single(failures);
        Assert.Equal("a", failure.SinkId);
        Assert.Equal("USB DAC", failure.DisplayName);
        Assert.True(failure.DeviceLost);
        Assert.False(failure.NeedsPassword);
    }

    [Fact]
    public void A_Device_Lost_Again_After_It_Came_Back_Is_Reported_Again()
    {
        using var bus = new AudioSinkBus();
        var failures = new List<SinkFailure>();
        bus.SinkFailed += (_, f) => failures.Add(f);
        bus.SetFormat(AudioFormat.CdDaStereo16);
        var working = new FakeSink("working");
        var flaky = new FakeSink("flaky");
        bus.Add(working);
        bus.Add(flaky);

        flaky.DeviceLost = true;
        bus.Write(PatternedPcm(TargetBytes));
        flaky.DeviceLost = false;
        bus.Write(PatternedPcm(TargetBytes));
        flaky.DeviceLost = true;
        bus.Write(PatternedPcm(TargetBytes));

        Assert.Equal(2, failures.Count);
        Assert.All(failures, f => Assert.Equal("flaky", f.SinkId));
    }

    [Fact]
    public void A_Removed_Sink_Readded_Under_The_Same_Id_Starts_With_A_Clean_Record()
    {
        using var bus = new AudioSinkBus();
        var failures = new List<SinkFailure>();
        bus.SinkFailed += (_, f) => failures.Add(f);
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(new FakeSink("working"));
        bus.Add(new FakeSink("a") { DeviceLost = true });

        bus.Write(PatternedPcm(TargetBytes));
        bus.Remove("a");
        bus.Add(new FakeSink("a") { DeviceLost = true });
        bus.Write(PatternedPcm(TargetBytes));

        Assert.Equal(2, failures.Count);
    }

    [Fact]
    public void Write_Fans_Out_To_Every_Attached_Sink()
    {
        using var bus = new AudioSinkBus();
        var a = new FakeSink("a");
        var b = new FakeSink("b");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(a);
        bus.Add(b);

        var pcm = PatternedPcm(TargetBytes);
        bus.Write(pcm);

        Assert.Single(a.Writes);
        Assert.Single(b.Writes);
        Assert.Equal(pcm, a.Writes[0]);
        Assert.Equal(pcm, b.Writes[0]);
    }

    [Fact]
    public void Small_Writes_Aggregate_Until_Target_Then_Fan_Out_Once()
    {
        using var bus = new AudioSinkBus();
        var sink = new FakeSink("agg");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(sink);

        // A read from a source can be a sliver of ~6ms; the bus
        // must coalesce them so sinks never see hardware-starving buffer sizes.
        var sliver = PatternedPcm((TargetBytes + 7) / 8);
        for (int i = 0; i < 7; i++)
        {
            bus.Write(sliver);
            Assert.Empty(sink.Writes);
        }
        bus.Write(sliver);

        var block = Assert.Single(sink.Writes);
        Assert.Equal(sliver.Length * 8, block.Length);
        Assert.Equal(sliver, block.Take(sliver.Length));
    }

    [Fact]
    public void Blocks_At_Or_Above_Target_Pass_Through_Immediately()
    {
        using var bus = new AudioSinkBus();
        var sink = new FakeSink("big");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(sink);

        // 44.1 kHz FLAC delivers ~93ms blocks - those must not pick up extra latency.
        var block = PatternedPcm(TargetBytes * 2);
        bus.Write(block);

        Assert.Single(sink.Writes);
        Assert.Equal(block, sink.Writes[0]);
    }

    [Fact]
    public void DrainAll_Writes_Pending_Tail_Then_Drains_Sinks()
    {
        using var bus = new AudioSinkBus();
        var sink = new FakeSink("drain");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(sink);

        // End of track: a sub-target sliver is still pending - it's the last
        // audio of the song and must reach the sink, not get dropped.
        var tail = PatternedPcm(TargetBytes / 4);
        bus.Write(tail);
        Assert.Empty(sink.Writes);

        bus.DrainAll();

        var block = Assert.Single(sink.Writes);
        Assert.Equal(tail, block);
        Assert.Equal(1, sink.DrainCount);
        Assert.Equal(0, sink.FlushCount);
    }

    [Fact]
    public void DrainAll_With_Nothing_Pending_Still_Drains_Sinks()
    {
        using var bus = new AudioSinkBus();
        var sink = new FakeSink("drain-empty");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(sink);

        bus.DrainAll();

        Assert.Empty(sink.Writes);
        Assert.Equal(1, sink.DrainCount);
    }

    [Fact]
    public void FlushAll_Drops_Pending_Aggregated_Audio()
    {
        using var bus = new AudioSinkBus();
        var sink = new FakeSink("flush");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(sink);

        // Seek: a sliver of the old position is pending - it must not leak
        // into the audio that fans out after the flush.
        var stale = new byte[TargetBytes / 2];
        Array.Fill(stale, (byte)0xEE);
        bus.Write(stale);
        bus.FlushAll();

        var fresh = PatternedPcm(TargetBytes);
        bus.Write(fresh);

        var block = Assert.Single(sink.Writes);
        Assert.Equal(fresh, block);
    }

    [Fact]
    public void Add_Deduplicates_By_Sink_Id()
    {
        using var bus = new AudioSinkBus();
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(new FakeSink("same"));
        bus.Add(new FakeSink("same"));
        Assert.Single(bus.Sinks);
    }

    [Fact]
    public void Remove_Disposes_Sink()
    {
        using var bus = new AudioSinkBus();
        var sink = new FakeSink("x");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(sink);

        bus.Remove("x");

        Assert.Empty(bus.Sinks);
        Assert.True(sink.IsDisposed);
    }

    [Fact]
    public void SetFormat_Opens_All_Sinks_To_New_Format()
    {
        using var bus = new AudioSinkBus();
        var a = new FakeSink("a");
        bus.Add(a);
        bus.SetFormat(AudioFormat.CdDaStereo16);

        Assert.True(a.IsOpen);
        Assert.Equal(44100, a.CurrentFormat!.Value.SampleRate);
    }

    [Fact]
    public void SetFormat_Reopens_Sinks_When_Rate_Changes()
    {
        using var bus = new AudioSinkBus();
        var sink = new FakeSink("hires");
        bus.Add(sink);
        bus.SetFormat(AudioFormat.CdDaStereo16);

        // Native-rate playback: a 192 kHz master follows a CD rip - the sink
        // must be closed and reopened at the new rate.
        var hires = AudioFormat.CdDaStereo16 with { SampleRate = 192000 };
        bus.SetFormat(hires);

        Assert.Equal(192000, sink.CurrentFormat!.Value.SampleRate);
        Assert.Equal(2, sink.OpenCount);
        Assert.Equal(1, sink.CloseCount);
    }

    [Fact]
    public void SetFormat_Same_Format_Does_Not_Reopen()
    {
        using var bus = new AudioSinkBus();
        var sink = new FakeSink("steady");
        bus.Add(sink);
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.SetFormat(AudioFormat.CdDaStereo16);

        Assert.Equal(1, sink.OpenCount);
        Assert.Equal(0, sink.CloseCount);
    }

    [Fact]
    public void MasterVolume_Scales_Samples_Before_Fanout()
    {
        using var bus = new AudioSinkBus
        {
            MasterVolume = 0.5f,
        };
        var sink = new FakeSink("scaled");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(sink);

        // First two S16 samples: [1000, 2000] → at 50% → [500, 1000]
        var source = new byte[TargetBytes];
        BitConverter.GetBytes((short)1000).CopyTo(source, 0);
        BitConverter.GetBytes((short)2000).CopyTo(source, 2);

        bus.Write(source);

        Assert.Single(sink.Writes);
        var seen = sink.Writes[0];
        var s1 = BitConverter.ToInt16(seen, 0);
        var s2 = BitConverter.ToInt16(seen, 2);
        Assert.InRange(s1, 499, 501);
        Assert.InRange(s2, 999, 1001);
    }

    /// <summary>The slider and the track's own volume together stop at full volume; the Sound Check gain comes on top.</summary>
    [Theory]
    [InlineData(0.5f, 1.5f, 1f, 750)]
    [InlineData(1f, 1.5f, 1f, 1000)]
    [InlineData(1f, 0.5f, 1f, 500)]
    [InlineData(0.8f, 1.5f, 1f, 1000)]
    [InlineData(1f, 1f, 2f, 2000)]
    [InlineData(0.5f, 1f, 2f, 1000)]
    [InlineData(1f, 2f, 2f, 2000)]
    [InlineData(1f, 1f, 9f, 4000)]
    [InlineData(1f, -0.5f, 1f, 0)]
    public void The_volume_the_tracks_own_volume_and_its_loudness_gain_act_together(float master, float own, float gain, int heard)
    {
        using var bus = new AudioSinkBus { MasterVolume = master, Sound = new TrackSound(own, gain) };
        var sink = new FakeSink("gain");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(sink);

        var source = new byte[TargetBytes];
        BitConverter.GetBytes((short)1000).CopyTo(source, 0);
        bus.Write(source);

        Assert.InRange(BitConverter.ToInt16(sink.Writes[0], 0), heard - 1, heard + 1);
    }

    [Fact]
    public void MasterVolume_At_Unity_Passes_Samples_Unchanged()
    {
        using var bus = new AudioSinkBus { MasterVolume = 1f };
        var sink = new FakeSink("passthrough");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(sink);

        var source = PatternedPcm(TargetBytes);
        bus.Write(source);

        Assert.Equal(source, sink.Writes[0]);
    }

    [Fact]
    public void The_depth_of_the_outputs_is_that_of_the_deepest_one_in_use()
    {
        using var bus = new AudioSinkBus();
        Assert.Equal(TimeSpan.Zero, bus.QueueDepth);

        var shallow = new FakeSink("shallow") { Depth = TimeSpan.FromMilliseconds(200) };
        var deep = new FakeSink("deep") { Depth = TimeSpan.FromMilliseconds(1200) };
        var broken = new FakeSink("broken") { Depth = null };
        bus.Add(broken);
        bus.Add(deep);
        bus.Add(shallow);

        // None of them is open: they hold nothing.
        Assert.Equal(TimeSpan.Zero, bus.QueueDepth);

        bus.SetFormat(AudioFormat.CdDaStereo16);
        Assert.Equal(TimeSpan.FromMilliseconds(1200), bus.QueueDepth);

        // Unplugged: nobody will hear what it holds.
        deep.DeviceLost = true;
        Assert.Equal(TimeSpan.FromMilliseconds(200), bus.QueueDepth);
    }

    [Fact]
    public void The_tail_goes_to_the_outputs_once_and_is_not_waited_for()
    {
        using var bus = new AudioSinkBus();
        var sink = new FakeSink("tail");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(sink);
        var pcm = PatternedPcm(TargetBytes / 4);

        bus.Write(pcm);
        Assert.Empty(sink.Writes);

        bus.WriteTail();
        bus.WriteTail();

        Assert.Equal(pcm, Assert.Single(sink.Writes));
        Assert.Equal(0, sink.DrainCount);
    }

    [Fact]
    public void Clear_Disposes_All_Sinks_And_Empties_List()
    {
        using var bus = new AudioSinkBus();
        var a = new FakeSink("a");
        var b = new FakeSink("b");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(a);
        bus.Add(b);

        bus.Clear();

        Assert.Empty(bus.Sinks);
        Assert.True(a.IsDisposed);
        Assert.True(b.IsDisposed);
    }

    /// <summary>
    /// The app's exit disposes the bus and the process ends right after it. A receiver's
    /// goodbye that is still on its way is waited for, so it gets out.
    /// </summary>
    [Fact]
    public void Dispose_waits_for_a_sink_that_is_still_closing()
    {
        var bus = new AudioSinkBus();
        var goodbye = new TaskCompletionSource();
        bus.Add(new FakeSink("a") { StillClosing = goodbye.Task });

        var sent = false;
        var receiver = new Thread(() =>
        {
            Thread.Sleep(300);
            sent = true;
            goodbye.SetResult();
        });
        receiver.Start();

        bus.Dispose();

        Assert.True(sent, "Dispose returned before the sink had finished closing");
        receiver.Join();
    }

    /// <summary>A receiver that never answers does not keep the app from closing.</summary>
    [Fact]
    public async Task Dispose_gives_up_on_a_sink_that_never_finishes_closing()
    {
        var bus = new AudioSinkBus();
        bus.Add(new FakeSink("a") { StillClosing = new TaskCompletionSource().Task });

        var dispose = Task.Run(bus.Dispose);
        var finished = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(15))) == dispose;

        Assert.True(finished, "Dispose was still waiting after 15 seconds");
    }

    /// <summary>Unticking an output happens on the UI thread: it does not wait for the goodbye.</summary>
    [Fact]
    public async Task Remove_does_not_wait_for_a_sink_that_is_still_closing()
    {
        using var bus = new AudioSinkBus();
        var goodbye = new TaskCompletionSource();
        bus.Add(new FakeSink("a") { StillClosing = goodbye.Task });

        var remove = Task.Run(() => bus.Remove("a"));
        var finished = await Task.WhenAny(remove, Task.Delay(TimeSpan.FromSeconds(2))) == remove;
        goodbye.SetResult();

        Assert.True(finished, "Remove was still waiting after 2 seconds");
    }

    [Fact]
    public void PauseAll_ResumeAll_FlushAll_Fan_Out_To_Every_Sink()
    {
        using var bus = new AudioSinkBus();
        var a = new FakeSink("a");
        var b = new FakeSink("b");
        bus.SetFormat(AudioFormat.CdDaStereo16);
        bus.Add(a);
        bus.Add(b);

        bus.PauseAll();
        bus.PauseAll();
        bus.ResumeAll();
        bus.FlushAll();

        Assert.Equal(2, a.PauseCount);
        Assert.Equal(2, b.PauseCount);
        Assert.Equal(1, a.ResumeCount);
        Assert.Equal(1, b.ResumeCount);
        Assert.Equal(1, a.FlushCount);
        Assert.Equal(1, b.FlushCount);
    }

    [Fact]
    public void AudioDeviceInfo_QualifiedId_RoundTrips()
    {
        var info = new AudioDeviceInfo
        {
            DeviceId = "0",
            DisplayName = "Test",
            ProviderId = "waveout",
            ProviderName = "Wave Out",
        };
        Assert.Equal("waveout:0", info.QualifiedId);

        var (providerId, deviceId) = AudioDeviceInfo.SplitQualified(info.QualifiedId);
        Assert.Equal("waveout", providerId);
        Assert.Equal("0", deviceId);
    }

    [Fact]
    public void AudioDeviceInfo_SplitQualified_Handles_Missing_Separator()
    {
        var (providerId, deviceId) = AudioDeviceInfo.SplitQualified("nothing");
        Assert.Equal("", providerId);
        Assert.Equal("nothing", deviceId);
    }
}
