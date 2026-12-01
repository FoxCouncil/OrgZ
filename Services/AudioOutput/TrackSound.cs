// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Services.AudioOutput;

/// <summary>
/// How one track is to sound, apart from the volume slider: what Get Info and Sound Check
/// set for it. It goes with the track to the playback engine, which puts it on the
/// <see cref="AudioSinkBus"/> together with the track's first sound, so no track is heard
/// with what was set for another.
/// </summary>
/// <param name="Volume">The track's own volume adjustment: 1 for none. It acts together with the volume slider, and the two never go past full volume.</param>
/// <param name="Normalization">The loudness gain of Sound Check (ReplayGain): 1 for none. It can be more than 1; the bus keeps samples inside their range.</param>
/// <param name="Equalizer">The equalizer preset, or null for none.</param>
public sealed record TrackSound(float Volume = 1f, float Normalization = 1f, EqualizerPreset? Equalizer = null)
{
    /// <summary>The sound as it is, with nothing changed.</summary>
    public static readonly TrackSound Plain = new();
}
