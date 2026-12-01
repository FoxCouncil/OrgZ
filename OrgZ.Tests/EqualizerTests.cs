// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using OrgZ.Services.AudioOutput;

namespace OrgZ.Tests;

/// <summary>
/// The equalizer of the audio bus. Each test sends real tones through the real bus to an
/// output that keeps what it is given, and measures the level that comes out.
/// </summary>
public sealed class EqualizerTests
{
    /// <summary>An output that keeps every sample. It is open, so it is the clock and the bus does not wait.</summary>
    private sealed class KeepingSink : IAudioSink
    {
        private readonly MemoryStream _pcm = new();

        public string Id => "keeping";
        public string DisplayName => "Keeping";
        public AudioFormat? CurrentFormat { get; private set; }
        public float Volume { get; set; } = 1f;
        public bool IsMuted { get; set; }
        public bool IsOpen => CurrentFormat.HasValue;

        public byte[] Pcm() => _pcm.ToArray();

        public void Forget() => _pcm.SetLength(0);

        public void Open(AudioFormat format) => CurrentFormat = format;

        public void Close() => CurrentFormat = null;

        public void Write(ReadOnlySpan<byte> pcm) => _pcm.Write(pcm);

        public void Pause()
        {
        }

        public void Resume()
        {
        }

        public void Flush()
        {
        }

        public void Drain()
        {
        }

        public void Dispose() => Close();
    }

    private static AudioFormat Stereo(int rate, int bits) => new() { SampleRate = rate, Channels = 2, BitsPerSample = bits, Encoding = AudioSampleEncoding.PcmSigned };

    private static EqualizerPreset Preset(float preamp = EqualizerPreset.UnityPreampDb, params (int Band, float Db)[] bands)
    {
        var levels = new float[10];
        foreach (var (band, db) in bands)
        {
            levels[band] = db;
        }
        return new EqualizerPreset("test", preamp, levels);
    }

    /// <summary>One second of a tone on the left, and on the right too unless <paramref name="rightSilent"/>.</summary>
    private static byte[] Tone(AudioFormat format, double hertz, double level, bool rightSilent = false)
    {
        var bytes = format.BitsPerSample / 8;
        var full = format.BitsPerSample == 32 ? 2147483647.0 : 32767.0;
        var pcm = new byte[format.SampleRate * format.BytesPerFrame];
        for (var frame = 0; frame < format.SampleRate; frame++)
        {
            var value = Math.Sin(2 * Math.PI * hertz * frame / format.SampleRate) * level * full;
            for (var channel = 0; channel < 2; channel++)
            {
                var sample = channel == 1 && rightSilent ? 0 : value;
                var at = (frame * format.BytesPerFrame) + (channel * bytes);
                if (bytes == 4)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(pcm.AsSpan(at), (int)sample);
                }
                else
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(at), (short)sample);
                }
            }
        }
        return pcm;
    }

    private static double[] Channel(byte[] pcm, AudioFormat format, int channel)
    {
        var bytes = format.BitsPerSample / 8;
        var full = format.BitsPerSample == 32 ? 2147483648.0 : 32768.0;
        var frames = pcm.Length / format.BytesPerFrame;
        var samples = new double[frames];
        for (var frame = 0; frame < frames; frame++)
        {
            var at = (frame * format.BytesPerFrame) + (channel * bytes);
            samples[frame] = (bytes == 4 ? BinaryPrimitives.ReadInt32LittleEndian(pcm.AsSpan(at)) : BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(at))) / full;
        }
        return samples;
    }

    /// <summary>The level of the second half of a signal (the filters have settled by then), in decibels.</summary>
    private static double LevelDb(double[] samples)
    {
        var half = samples.AsSpan(samples.Length / 2);
        double sum = 0;
        foreach (var sample in half)
        {
            sum += sample * sample;
        }
        return 10 * Math.Log10(sum / half.Length);
    }

    /// <summary>What the bus gives its output for one second of a tone, with a setting.</summary>
    private static byte[] Through(EqualizerPreset? preset, AudioFormat format, byte[] pcm)
    {
        using var bus = new AudioSinkBus();
        var sink = new KeepingSink();
        bus.SetFormat(format);
        bus.Add(sink);
        sink.Open(format);
        bus.Sound = new TrackSound(Equalizer: preset);

        // In the 50 ms pieces an engine gives.
        var piece = format.BytesPerSecond / 20;
        for (var at = 0; at < pcm.Length; at += piece)
        {
            bus.Write(pcm.AsSpan(at, Math.Min(piece, pcm.Length - at)));
        }
        return sink.Pcm();
    }

    /// <summary>How many decibels a setting adds to a tone of a pitch.</summary>
    private static double ChangeDb(EqualizerPreset preset, double hertz, int rate = 44100, int bits = 32)
    {
        var format = Stereo(rate, bits);
        var tone = Tone(format, hertz, 0.05);
        return LevelDb(Channel(Through(preset, format, tone), format, 0)) - LevelDb(Channel(tone, format, 0));
    }

    // ── No change ─────────────────────────────────────────────

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public void With_no_setting_every_sample_passes_as_it_came(int bits)
    {
        var format = Stereo(44100, bits);
        var tone = Tone(format, 1000, 0.8);

        Assert.Equal(tone, Through(null, format, tone));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public void The_Flat_preset_passes_every_sample_as_it_came(int bits)
    {
        var format = Stereo(96000, bits);
        var tone = Tone(format, 1000, 0.8);

        Assert.Equal(tone, Through(EqualizerPresets.ByName("Flat"), format, tone));
    }

    // ── One band ──────────────────────────────────────────────

    [Theory]
    [InlineData(1, 62.5, 12)]
    [InlineData(5, 1000, 12)]
    [InlineData(5, 1000, -12)]
    [InlineData(8, 8000, 6)]
    [InlineData(0, 31.25, -9)]
    public void A_band_changes_a_tone_at_its_centre_by_the_decibels_it_is_set_to(int band, double hertz, float decibels)
    {
        Assert.Equal(decibels, ChangeDb(Preset(bands: (band, decibels)), hertz), 0.5);
    }

    [Theory]
    [InlineData(62.5)]
    [InlineData(16000)]
    public void A_band_leaves_a_tone_four_octaves_away_as_it_was(double hertz)
    {
        Assert.Equal(0, ChangeDb(Preset(bands: (5, 12f)), hertz), 0.5);
    }

    [Theory]
    [InlineData(44100, 16)]
    [InlineData(48000, 32)]
    [InlineData(96000, 32)]
    [InlineData(192000, 32)]
    public void A_band_is_at_the_same_pitch_at_every_sample_rate_and_depth(int rate, int bits)
    {
        Assert.Equal(9, ChangeDb(Preset(bands: (3, 9f)), 250, rate, bits), 0.5);
    }

    [Fact]
    public void A_band_above_what_the_sample_rate_can_hold_changes_nothing()
    {
        // 16 kHz in a stream of 22.05 kHz samples a second: the band has no place there.
        Assert.Equal(0, ChangeDb(Preset(bands: (9, 12f)), 1000, 22050), 0.1);
    }

    // ── The whole signal ──────────────────────────────────────

    [Theory]
    [InlineData(6f, -6.0)]
    [InlineData(0f, -12.0)]
    [InlineData(15f, 3.0)]
    public void The_preamp_sets_the_level_of_the_whole_signal_with_twelve_as_no_change(float preamp, double expected)
    {
        Assert.Equal(expected, ChangeDb(Preset(preamp), 440), 0.1);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public void A_sample_that_would_go_past_full_scale_stays_at_full_scale(int bits)
    {
        var format = Stereo(44100, bits);
        var loud = Tone(format, 1000, 0.9);

        var left = Channel(Through(Preset(bands: (5, 12f)), format, loud), format, 0);
        var before = Channel(loud, format, 0);

        // Held at the top and the bottom, never wrapped to the other side: the output has the
        // sign of the input wherever the input is well away from zero.
        Assert.InRange(left.Max(), 0.9999, 1.0);
        Assert.Equal(-1.0, left.Min(), 4);
        for (var i = left.Length / 2; i < left.Length; i++)
        {
            if (Math.Abs(before[i]) > 0.5)
            {
                Assert.True(Math.Sign(left[i]) == Math.Sign(before[i]), $"sample {i} went from {before[i]:0.00} to {left[i]:0.00}");
            }
        }
    }

    [Fact]
    public void Each_channel_is_filtered_by_itself()
    {
        var format = Stereo(44100, 32);
        var leftOnly = Tone(format, 1000, 0.05, rightSilent: true);

        var result = Through(Preset(bands: (5, 12f)), format, leftOnly);

        Assert.All(Channel(result, format, 1), sample => Assert.Equal(0.0, sample));
        Assert.Equal(12, LevelDb(Channel(result, format, 0)) - LevelDb(Channel(leftOnly, format, 0)), 0.5);
    }

    [Fact]
    public void A_preset_that_comes_back_does_not_ring_with_the_sound_it_last_worked_on()
    {
        var format = Stereo(44100, 32);
        using var bus = new AudioSinkBus();
        var sink = new KeepingSink();
        bus.SetFormat(format);
        bus.Add(sink);
        sink.Open(format);
        var preset = new TrackSound(Equalizer: Preset(bands: (1, 12f)));

        // A loud low tone, cut off at its peak, then a track with no preset.
        bus.Sound = preset;
        var tone = Tone(format, 62.5, 0.5);
        bus.Write(tone.AsSpan(0, format.BytesPerSecond / 2 + (format.BytesPerFrame * 176)));
        bus.Sound = TrackSound.Plain;
        bus.Write(new byte[format.BytesPerSecond / 10]);
        sink.Forget();

        // A track with the first preset again. It starts with silence, and must come out so.
        bus.Sound = preset;
        bus.Write(new byte[format.BytesPerSecond / 10]);

        Assert.All(sink.Pcm(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void A_flush_ends_the_ringing_of_what_played_before()
    {
        var format = Stereo(44100, 32);
        using var bus = new AudioSinkBus();
        var sink = new KeepingSink();
        bus.SetFormat(format);
        bus.Add(sink);
        sink.Open(format);
        bus.Sound = new TrackSound(Equalizer: Preset(bands: (1, 12f)));

        // A loud low tone, cut off at its peak: the filter rings on after it.
        var tone = Tone(format, 62.5, 0.5);
        bus.Write(tone.AsSpan(0, format.BytesPerSecond / 2 + (format.BytesPerFrame * 176)));

        // A seek: what plays next is silence, and it must come out as silence.
        bus.FlushAll();
        sink.Forget();
        bus.Write(new byte[format.BytesPerSecond / 10]);

        Assert.All(sink.Pcm(), value => Assert.Equal(0, value));
    }

    // ── The presets ───────────────────────────────────────────

    [Fact]
    public void There_are_eighteen_presets_with_ten_bands_each_and_each_is_found_by_its_name()
    {
        Assert.Equal(18, EqualizerPresets.All.Count);
        Assert.Equal(18, EqualizerPresets.All.Select(preset => preset.Name).Distinct().Count());
        Assert.All(EqualizerPresets.All, preset => Assert.Equal(10, preset.BandsDb.Length));
        Assert.All(EqualizerPresets.All, preset => Assert.Same(preset, EqualizerPresets.ByName(preset.Name)));

        Assert.Null(EqualizerPresets.ByName(null));
        Assert.Null(EqualizerPresets.ByName(""));
        Assert.Null(EqualizerPresets.ByName("None"));
        Assert.Null(EqualizerPresets.ByName("rock"));
    }

    /// <summary>
    /// A preset is heard as its name says. The numbers: the level of a tone at a band's
    /// centre is the band's own setting plus what its neighbours add, plus the preamp.
    /// </summary>
    [Theory]
    [InlineData("Full bass", 62.5, 1000)]
    [InlineData("Full treble", 8000, 125)]
    [InlineData("Rock", 62.5, 250)]
    [InlineData("Rock", 8000, 250)]
    [InlineData("Classical", 500, 8000)]
    public void A_named_preset_makes_one_pitch_louder_than_another(string name, double louder, double quieter)
    {
        var preset = EqualizerPresets.ByName(name)!;

        Assert.True(ChangeDb(preset, louder) > ChangeDb(preset, quieter) + 6, $"{name}: {louder} Hz came out at {ChangeDb(preset, louder):0.0} dB, {quieter} Hz at {ChangeDb(preset, quieter):0.0} dB");
    }

    [Fact]
    public void No_preset_makes_a_sound_that_is_not_a_number()
    {
        var format = Stereo(44100, 32);
        var tone = Tone(format, 440, 0.25);

        foreach (var preset in EqualizerPresets.All)
        {
            var left = Channel(Through(preset, format, tone), format, 0);
            Assert.All(left, sample => Assert.InRange(sample, -1.0, 1.0));
            Assert.True(LevelDb(left) > -60, $"{preset.Name} gave silence");
        }
    }
}
