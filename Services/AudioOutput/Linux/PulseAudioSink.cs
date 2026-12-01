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
/// thread (the playback engine's pump): a full buffer is what makes this output the
/// clock of playback. The buffer is <see cref="BufferMs"/> long.
/// </para>
/// <para>
/// <c>pa_simple</c> has no pause. A pause here takes back what the server has not played
/// yet and a resume writes it again, so the sink keeps the last sound it has written.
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

    /// <summary>
    /// How much the server is asked to buffer. Left to itself it takes up to two seconds,
    /// and it does not say so before it is asked while it plays.
    /// </summary>
    internal const int BufferMs = 400;

    /// <summary>How much of what was written is kept for a pause: all that the buffer can hold.</summary>
    private const int RecentMs = BufferMs;

    // What was written last, and when. No time: nothing was, or all of it has been played
    // or dropped. Under the lock, like _held.
    private RecentSound _recent = new(0);
    private long? _lastWrite;

    // From a pause until the resume: the sound to write then. Null while not paused.
    private MemoryStream? _held;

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

    /// <summary>The buffer that was asked for, which is full while anything plays. A fixed figure: see IAudioSink.OutputLatency.</summary>
    public TimeSpan OutputLatency => IsOpen ? TimeSpan.FromMilliseconds(BufferMs) : TimeSpan.Zero;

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

            var buffer = new PulseNative.pa_buffer_attr
            {
                maxlength = uint.MaxValue,
                tlength = (uint)BytesFor(format, BufferMs),
                prebuf = uint.MaxValue,
                minreq = uint.MaxValue,
                fragsize = uint.MaxValue,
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
                ref buffer,
                out err);

            if (_stream == IntPtr.Zero)
            {
                throw new InvalidOperationException($"pa_simple_new failed: pa error {err}");
            }

            CurrentFormat = format;
            _recent = new RecentSound(BytesFor(format, RecentMs));
            ForgetLocked();
            _log.Information("PulseAudioSink opened: device={Device} {Rate}Hz {Channels}ch", _deviceName ?? "default", format.SampleRate, format.Channels);
        }
    }

    /// <summary>The bytes of a time, in whole frames.</summary>
    private static int BytesFor(AudioFormat format, double milliseconds)
    {
        var bytes = (int)(format.BytesPerSecond * milliseconds / 1000.0);
        return bytes - (bytes % format.BytesPerFrame);
    }

    /// <summary>Nothing that was written is to be heard any more, and the sink is not paused.</summary>
    private void ForgetLocked()
    {
        _recent.Clear();
        _lastWrite = null;
        _held = null;
    }

    /// <summary>
    /// How much of what was written the server still holds, or null when it cannot say.
    ///
    /// Its latency figure counts the device behind it too. Sound that is already in a device
    /// the server cannot take it back from (Bluetooth, a remote desktop) is played whatever
    /// happens here, and a drain does not wait for it. So this is never more than the buffer
    /// can still hold: all of it just after a write, and less by the time since. A stream
    /// that stalled has played everything, whatever the device behind it adds.
    /// </summary>
    private TimeSpan? ServerQueueLocked()
    {
        if (_lastWrite is not { } lastWrite)
        {
            return TimeSpan.Zero;
        }

        var microseconds = PulseNative.pa_simple_get_latency(_stream, out var err);
        if (microseconds == ulong.MaxValue)
        {
            _log.Warning("pa_simple_get_latency failed: pa error {Error}", err);
            return null;
        }

        var most = Math.Max(0, BufferMs - System.Diagnostics.Stopwatch.GetElapsedTime(lastWrite).TotalMilliseconds);
        return TimeSpan.FromMilliseconds(Math.Min(microseconds / 1000.0, most));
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

            // A buffer that was on its way when the pause came: it plays after the resume.
            if (_held is { } held)
            {
                held.Write(output);
                return;
            }

            WriteLocked(output);
        }
    }

    private void WriteLocked(ReadOnlySpan<byte> output)
    {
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
                    return;
                }

                if (_writeFailing)
                {
                    _writeFailing = false;
                    _log.Information("PulseAudioSink {Id}: pa_simple_write recovered", Id);
                }
            }
        }

        _recent.Write(output);
        _lastWrite = System.Diagnostics.Stopwatch.GetTimestamp();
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
        // pa_simple doesn't expose cork/pause. What the server has not played yet is dropped
        // there, so the pause is heard at once, and kept here for the resume.
        lock (_lifecycle)
        {
            if (_stream == IntPtr.Zero || _held is not null || CurrentFormat is not { } format)
            {
                return;
            }

            var unheard = _recent.Last(BytesFor(format, (ServerQueueLocked() ?? TimeSpan.Zero).TotalMilliseconds));
            PulseNative.pa_simple_flush(_stream, out _);

            ForgetLocked();
            _held = new MemoryStream();
            _held.Write(unheard);
        }
    }

    public void Resume()
    {
        lock (_lifecycle)
        {
            if (_stream == IntPtr.Zero || _held is not { } held)
            {
                return;
            }

            _held = null;
            if (held.Length > 0)
            {
                WriteLocked(held.GetBuffer().AsSpan(0, (int)held.Length));
            }
        }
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

            // Also ends a pause: a stop or a new track comes with no resume, and what is
            // written next must be heard. A seek while paused pauses again by itself.
            ForgetLocked();

            if (PulseNative.pa_simple_flush(_stream, out var err) < 0)
            {
                _log.Warning("pa_simple_flush failed: pa error {Error}", err);
            }
        }
    }

    /// <summary>
    /// What the sound server still holds. While paused: what is kept for the resume.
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

                if (_held is { } held && CurrentFormat is { BytesPerSecond: > 0 } format)
                {
                    return TimeSpan.FromSeconds((double)held.Length / format.BytesPerSecond);
                }

                return ServerQueueLocked() ?? TimeSpan.Zero;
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
            // Paused: nothing plays, so there is nothing to wait for.
            if (_disposed || _stream == IntPtr.Zero || _held is not null)
            {
                return;
            }

            if (PulseNative.pa_simple_drain(_stream, out var err) < 0)
            {
                _log.Warning("pa_simple_drain failed: pa error {Error}", err);
            }

            // All of it has been played: a pause after this has nothing to keep.
            ForgetLocked();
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
