// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Runtime.InteropServices;
using Serilog;

namespace OrgZ.Services.AudioOutput.Linux;

/// <summary>
/// <see cref="IAudioSink"/> backed by PulseAudio's <c>pa_simple</c> API.
/// PulseAudio is the near-universal audio server on modern Linux desktops
/// (GNOME, KDE) and PipeWire exposes a PulseAudio-compatible socket, so
/// this one implementation covers both.  ALSA-only / JACK-only users fall
/// back to the "default" device when PulseAudio isn't installed.
/// </summary>
/// <remarks>
/// <para>
/// Per-sink volume is applied by scaling samples before <c>pa_simple_write</c>
/// - the simple API doesn't expose stream volume control, and going through
/// the full async API for volume alone isn't worth the complexity.
/// </para>
/// <para>
/// <c>pa_simple</c> writes are blocking - they return when PulseAudio has
/// accepted the data into its buffer.  This is fine on our audio worker
/// thread (the playback engine's pump) as long as it is not held up for long, and
/// the buffer is sized for ~500ms so normal playback never sees a block.
/// </para>
/// </remarks>
internal sealed class PulseAudioSink : IAudioSink
{
    private static readonly ILogger _log = Logging.For("PulseAudioSink");

    private readonly object _lifecycle = new();
    private readonly string? _deviceName;
    private IntPtr _stream;
    private float _volume = 1f;
    // User-controlled mute (Settings dialog checkbox) - only the IsMuted
    // setter touches this. Stays sticky across track changes. Previously this
    // field was shared with the Pause() soft-mute, which meant a missed
    // Resume would silently flip the user-facing mute on.
    private bool _userMuted;
    private bool _disposed;
    private byte[]? _scratch;

    public PulseAudioSink(string qualifiedId, string displayName, string? deviceName)
    {
        Id = qualifiedId;
        DisplayName = displayName;
        _deviceName = deviceName;
    }

    public string Id { get; }
    public string DisplayName { get; }
    public AudioFormat? CurrentFormat { get; private set; }
    public bool IsOpen => _stream != IntPtr.Zero;

    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0f, 1f);
    }

    public bool IsMuted
    {
        get => _userMuted;
        set => _userMuted = value;
    }

    public void Open(AudioFormat format)
    {
        lock (_lifecycle)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(PulseAudioSink));
            }
            if (_stream != IntPtr.Zero)
            {
                return;
            }

            var spec = new PulseNative.pa_sample_spec
            {
                format = format.BitsPerSample > 16 ? PulseNative.PA_SAMPLE_S32LE : PulseNative.PA_SAMPLE_S16LE,
                rate = (uint)format.SampleRate,
                channels = (byte)format.Channels,
            };

            int err;
            _stream = PulseNative.pa_simple_new(
                IntPtr.Zero,
                "OrgZ",
                PulseNative.PA_STREAM_PLAYBACK,
                _deviceName,
                "Music",
                ref spec,
                IntPtr.Zero,
                IntPtr.Zero,
                out err);

            if (_stream == IntPtr.Zero)
            {
                throw new InvalidOperationException($"pa_simple_new failed: pa error {err}");
            }

            CurrentFormat = format;
            _log.Information("PulseAudioSink opened: device={Device} {Rate}Hz {Channels}ch", _deviceName ?? "default", format.SampleRate, format.Channels);
        }
    }

    public void Write(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length == 0)
        {
            return;
        }

        // Hold _lifecycle across the native call. The audio thread races
        // with view-switch teardown (Close → pa_simple_free); without the lock
        // the worker reads _stream as non-zero, Close frees it, then pa_simple_write
        // hits the freed pa_stream and libpulse asserts (process abort).
        lock (_lifecycle)
        {
            if (_disposed || _stream == IntPtr.Zero)
            {
                return;
            }

            ReadOnlySpan<byte> output = pcm;
            bool silence = _userMuted;

            if (silence || _volume < 0.999f)
            {
                if (_scratch == null || _scratch.Length < pcm.Length)
                {
                    _scratch = new byte[pcm.Length];
                }

                if (silence)
                {
                    _scratch.AsSpan(0, pcm.Length).Clear();
                }
                else if (CurrentFormat is { BitsPerSample: > 16 })
                {
                    PcmMath.ScaleS32(pcm, _scratch.AsSpan(0, pcm.Length), _volume);
                }
                else
                {
                    PcmMath.ScaleS16(pcm, _scratch.AsSpan(0, pcm.Length), _volume);
                }
                output = _scratch.AsSpan(0, pcm.Length);
            }

            unsafe
            {
                fixed (byte* p = output)
                {
                    int rc = PulseNative.pa_simple_write(_stream, (IntPtr)p, (UIntPtr)output.Length, out var err);
                    // A dead server (pulseaudio restart, pipewire crash) fails every write from
                    // here on while IsOpen stays true - without this check the sink plays
                    // nothing, silently, forever. Log the transition once, not per buffer.
                    if (rc < 0)
                    {
                        if (!_writeFailing)
                        {
                            _writeFailing = true;
                            _log.Warning("PulseAudioSink {Id}: pa_simple_write failed (err={Err}) — audio is not reaching the server", Id, err);
                        }
                    }
                    else if (_writeFailing)
                    {
                        _writeFailing = false;
                        _log.Information("PulseAudioSink {Id}: pa_simple_write recovered", Id);
                    }
                }
            }
        }
    }

    // Read by the bus from the audio thread and by the UI through IsDeviceLost.
    private volatile bool _writeFailing;

    /// <summary>
    /// True while the server refuses audio. A refused write returns at once, so this sink is
    /// no clock for as long as it lasts.
    /// </summary>
    public bool IsDeviceLost => _writeFailing;


    public void Pause()
    {
        // pa_simple doesn't expose cork/pause. Drop whatever is queued in the
        // server-side buffer so the listener doesn't hear the next ~50ms after
        // they hit pause. The engine also stops writing until Resume,
        // so flushing is sufficient - we don't need a "paused" flag that gates
        // Write (the old design did, and a missed Resume left audio stuck off).
        lock (_lifecycle)
        {
            if (_stream != IntPtr.Zero)
            {
                PulseNative.pa_simple_flush(_stream, out _);
            }
        }
    }

    public void Resume()
    {
        // No-op: Pause() flushes the queue, and the engine goes on
        // writing on its own. Kept on the interface for parity with other
        // sinks (Core Audio, WaveOut) where Resume does real work.
    }

    public void Flush()
    {
        // pa_simple_flush drops whatever audio is queued in the server buffer
        // so the listener doesn't hear the tail of the previous track after a
        // seek / source switch. Earlier this method latched _muted=true and
        // relied on Resume() to clear it - but seek/track-switch paths don't
        // call Resume(), so the "Default" sink could end up permanently silent
        // while a freshly-Open()ed sink (selected by hand) still worked.
        lock (_lifecycle)
        {
            if (_stream == IntPtr.Zero)
            {
                return;
            }

            if (PulseNative.pa_simple_flush(_stream, out var err) < 0)
            {
                _log.Warning("pa_simple_flush failed: pa error {Error}", err);
            }
        }
    }

    /// <summary>
    /// What the sound server says it still has to play. It decides the size of its buffer
    /// itself (up to two seconds), so nothing here can know it without asking.
    /// </summary>
    public TimeSpan QueueDepth
    {
        get
        {
            lock (_lifecycle)
            {
                if (_disposed || _stream == IntPtr.Zero)
                {
                    return TimeSpan.Zero;
                }

                var microseconds = PulseNative.pa_simple_get_latency(_stream, out var err);
                if (microseconds == ulong.MaxValue)
                {
                    _log.Warning("pa_simple_get_latency failed: pa error {Error}", err);
                    return TimeSpan.Zero;
                }

                // More than any buffer holds is a wrong answer, and the display would wait for it.
                return TimeSpan.FromMilliseconds(Math.Min(microseconds / 1000.0, 5000));
            }
        }
    }

    public void Drain()
    {
        // pa_simple_drain blocks until the server has played everything we
        // wrote - exactly the end-of-track semantic. Hold _lifecycle for the
        // same freed-stream race as Write.
        lock (_lifecycle)
        {
            if (_disposed || _stream == IntPtr.Zero)
            {
                return;
            }

            if (PulseNative.pa_simple_drain(_stream, out var err) < 0)
            {
                _log.Warning("pa_simple_drain failed: pa error {Error}", err);
            }
        }
    }

    public void Close()
    {
        lock (_lifecycle)
        {
            if (_stream != IntPtr.Zero)
            {
                PulseNative.pa_simple_free(_stream);
                _stream = IntPtr.Zero;
                _writeFailing = false;
                CurrentFormat = null;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Close();
    }
}
