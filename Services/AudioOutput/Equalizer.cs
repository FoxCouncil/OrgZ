// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;

namespace OrgZ.Services.AudioOutput;

/// <summary>
/// One equalizer setting: a name, a level for the whole signal, and a level for each of the
/// ten bands, in decibels.
/// </summary>
/// <param name="Name">The name shown in Get Info and stored with a track.</param>
/// <param name="PreampDb">
/// The level of the whole signal, on the scale these presets come with: 12 is "no change".
/// A preset that lifts bands has a lower value, to leave room for the lift.
/// </param>
/// <param name="BandsDb">The level of each band of <see cref="EqualizerPresets.BandFrequencies"/>.</param>
public sealed record EqualizerPreset(string Name, float PreampDb, float[] BandsDb)
{
    /// <summary>The preamp value that changes nothing.</summary>
    public const float UnityPreampDb = 12f;

    /// <summary>True when the setting changes no sample: every band at 0 and the preamp at unity.</summary>
    public bool IsFlat => Math.Abs(PreampDb - UnityPreampDb) < 0.001f && BandsDb.All(band => Math.Abs(band) < 0.001f);
}

/// <summary>
/// The equalizer settings a track can have. The names, their order and their values are the
/// presets of the player this app used before (the classic ten-band set that many players
/// share), so a preset stored with a track by an older version is still found by its name.
/// </summary>
public static class EqualizerPresets
{
    /// <summary>The centre of each band, in hertz. One octave apart.</summary>
    public static readonly float[] BandFrequencies = [31.25f, 62.5f, 125f, 250f, 500f, 1000f, 2000f, 4000f, 8000f, 16000f];

    public static readonly IReadOnlyList<EqualizerPreset> All =
    [
        new("Flat", 12f, [0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f]),
        new("Classical", 12f, [0f, 0f, 0f, 0f, 0f, 0f, -7.2f, -7.2f, -7.2f, -9.6f]),
        new("Club", 6f, [0f, 0f, 8f, 5.6f, 5.6f, 5.6f, 3.2f, 0f, 0f, 0f]),
        new("Dance", 5f, [9.6f, 7.2f, 2.4f, 0f, 0f, -5.6f, -7.2f, -7.2f, 0f, 0f]),
        new("Full bass", 5f, [-8f, 9.6f, 9.6f, 5.6f, 1.6f, -4f, -8f, -10.4f, -11.2f, -11.2f]),
        new("Full bass and treble", 4f, [7.2f, 5.6f, 0f, -7.2f, -4.8f, 1.6f, 8f, 11.2f, 12f, 12f]),
        new("Full treble", 3f, [-9.6f, -9.6f, -9.6f, -4f, 2.4f, 11.2f, 16f, 16f, 16f, 16.8f]),
        new("Headphones", 4f, [4.8f, 11.2f, 5.6f, -3.2f, -2.4f, 1.6f, 4.8f, 9.6f, 12.8f, 14.4f]),
        new("Large Hall", 5f, [10.4f, 10.4f, 5.6f, 5.6f, 0f, -4.8f, -4.8f, -4.8f, 0f, 0f]),
        new("Live", 7f, [-4.8f, 0f, 4f, 5.6f, 5.6f, 5.6f, 4f, 2.4f, 2.4f, 2.4f]),
        new("Party", 6f, [7.2f, 7.2f, 0f, 0f, 0f, 0f, 0f, 0f, 7.2f, 7.2f]),
        new("Pop", 6f, [-1.6f, 4.8f, 7.2f, 8f, 5.6f, 0f, -2.4f, -2.4f, -1.6f, -1.6f]),
        new("Reggae", 8f, [0f, 0f, 0f, -5.6f, 0f, 6.4f, 6.4f, 0f, 0f, 0f]),
        new("Rock", 5f, [8f, 4.8f, -5.6f, -8f, -3.2f, 4f, 8.8f, 11.2f, 11.2f, 11.2f]),
        new("Ska", 6f, [-2.4f, -4.8f, -4f, 0f, 4f, 5.6f, 8.8f, 9.6f, 11.2f, 9.6f]),
        new("Soft", 5f, [4.8f, 1.6f, 0f, -2.4f, 0f, 4f, 8f, 9.6f, 11.2f, 12f]),
        new("Soft rock", 7f, [4f, 4f, 2.4f, 0f, -4f, -5.6f, -3.2f, 0f, 2.4f, 8.8f]),
        new("Techno", 5f, [8f, 5.6f, 0f, -5.6f, -4.8f, 0f, 8f, 9.6f, 9.6f, 8.8f]),
    ];

    /// <summary>The preset with this name, or null: no name, or a name no preset has.</summary>
    public static EqualizerPreset? ByName(string? name)
        => string.IsNullOrEmpty(name) ? null : All.FirstOrDefault(preset => preset.Name == name);
}

/// <summary>
/// A ten-band equalizer for interleaved signed PCM, 16 or 32 bits. Each band is one peaking
/// filter, one octave wide; the bands run one after the other, then the level of the whole
/// signal is set. A sample that would go past full scale stays at full scale.
///
/// Used by the audio bus on its audio thread only. It keeps filter memory from one buffer to
/// the next, and starts that memory again when the setting, the sample rate or the channel
/// count changes.
/// </summary>
internal sealed class TenBandEqualizer
{
    // One octave between the half-gain points of a band.
    private const double BandQ = 1.41;

    private EqualizerPreset? _preset;
    private int _sampleRate;
    private int _channels;

    private int _bands;
    private double[] _b0 = [];
    private double[] _b1 = [];
    private double[] _b2 = [];
    private double[] _a1 = [];
    private double[] _a2 = [];
    private double[] _z1 = [];
    private double[] _z2 = [];
    private double _gain = 1.0;

    /// <summary>Forgets the sound that went before: the next buffer starts from silence.</summary>
    public void Reset()
    {
        Array.Clear(_z1);
        Array.Clear(_z2);
    }

    /// <summary>
    /// Writes the equalized form of <paramref name="source"/> to <paramref name="destination"/>,
    /// which is as long. Both hold whole frames of <paramref name="format"/>.
    /// </summary>
    public void Process(ReadOnlySpan<byte> source, Span<byte> destination, AudioFormat format, EqualizerPreset preset)
    {
        if (!ReferenceEquals(preset, _preset) || format.SampleRate != _sampleRate || format.Channels != _channels)
        {
            Configure(preset, format.SampleRate, format.Channels);
        }

        var channels = _channels;
        var bands = _bands;
        var wide = format.BitsPerSample == 32;
        var bytesPerSample = wide ? 4 : 2;
        var full = wide ? 2147483648.0 : 32768.0;
        var samples = source.Length / bytesPerSample;

        for (var i = 0; i < samples; i++)
        {
            var at = i * bytesPerSample;
            var channel = i % channels;
            double x = wide ? BinaryPrimitives.ReadInt32LittleEndian(source[at..]) : BinaryPrimitives.ReadInt16LittleEndian(source[at..]);
            x /= full;

            var state = channel * bands;
            for (var band = 0; band < bands; band++)
            {
                // Transposed direct form II: two numbers of memory per band and channel.
                var y = (_b0[band] * x) + _z1[state + band];
                _z1[state + band] = (_b1[band] * x) - (_a1[band] * y) + _z2[state + band];
                _z2[state + band] = (_b2[band] * x) - (_a2[band] * y);
                x = y;
            }

            var scaled = Math.Round(x * _gain * full);
            if (wide)
            {
                BinaryPrimitives.WriteInt32LittleEndian(destination[at..], (int)Math.Clamp(scaled, int.MinValue, int.MaxValue));
            }
            else
            {
                BinaryPrimitives.WriteInt16LittleEndian(destination[at..], (short)Math.Clamp(scaled, short.MinValue, short.MaxValue));
            }
        }
    }

    private void Configure(EqualizerPreset preset, int sampleRate, int channels)
    {
        _preset = preset;
        _sampleRate = sampleRate;
        _channels = Math.Max(1, channels);

        List<(double B0, double B1, double B2, double A1, double A2)> filters = [];
        for (var band = 0; band < EqualizerPresets.BandFrequencies.Length && band < preset.BandsDb.Length; band++)
        {
            var frequency = EqualizerPresets.BandFrequencies[band];
            var decibels = preset.BandsDb[band];

            // A band at 0 changes nothing, and a band at or above half the sample rate has no
            // place in the signal (16 kHz in a 22.05 kHz stream): neither gets a filter.
            if (Math.Abs(decibels) < 0.001f || frequency >= sampleRate * 0.45)
            {
                continue;
            }

            // The peaking filter of the Audio EQ Cookbook (R. Bristow-Johnson).
            var a = Math.Pow(10, decibels / 40.0);
            var w0 = 2 * Math.PI * frequency / sampleRate;
            var alpha = Math.Sin(w0) / (2 * BandQ);
            var cos = Math.Cos(w0);
            var a0 = 1 + (alpha / a);
            filters.Add(((1 + (alpha * a)) / a0, -2 * cos / a0, (1 - (alpha * a)) / a0, -2 * cos / a0, (1 - (alpha / a)) / a0));
        }

        _bands = filters.Count;
        _b0 = filters.Select(f => f.B0).ToArray();
        _b1 = filters.Select(f => f.B1).ToArray();
        _b2 = filters.Select(f => f.B2).ToArray();
        _a1 = filters.Select(f => f.A1).ToArray();
        _a2 = filters.Select(f => f.A2).ToArray();
        _z1 = new double[_bands * _channels];
        _z2 = new double[_bands * _channels];
        _gain = Math.Pow(10, (preset.PreampDb - EqualizerPreset.UnityPreampDb) / 20.0);
    }
}
