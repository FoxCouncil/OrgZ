// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.AudioOutput;
using OrgZ.Services.AudioVisualization;
using Serilog;

namespace OrgZ.Services;

/// <summary>
/// Plays a <see cref="PlaybackSource"/>: a pump thread opens the source, reads its PCM, and
/// hands it to the <see cref="AudioSinkBus"/>, which keeps the pace of the output. The bus
/// gets the sound in the format the source gives it; at unity gain every bit reaches the
/// output as the source made it.
///
/// <b>Seek</b> opens the source again at the new position. <b>Pause</b> holds the pump and
/// pauses the outputs. At the <b>end</b> the outputs play out what they hold, then
/// <see cref="EndReached"/> is raised.
///
/// The engine feeds the shared <see cref="AudioTap"/>, so the level meter and the
/// visualizers see the same sound. Events are raised on the pump thread; a caller that
/// touches the window goes to the UI thread itself. Each event names the source it is of:
/// by the time a caller handles one on another thread, another source can be playing.
/// </summary>
public sealed class PcmPlaybackEngine : IDisposable
{
    private static readonly ILogger _log = Logging.For("PcmPlaybackEngine");

    private readonly AudioSinkBus _bus;
    private readonly AudioTap _tap;
    private readonly object _lifecycle = new();
    private readonly ManualResetEventSlim _resumeGate = new(initialState: true);

    private PlaybackSource? _source;
    private TrackSound _sound = TrackSound.Plain;
    private PcmReader? _reader;
    private Thread? _pumpThread;
    private CancellationTokenSource? _pumpCts;
    private int _sessionId;

    private int _sampleRate;
    private long _baseMs;
    private long _framesDelivered;
    private volatile bool _isPlaying;
    private volatile bool _isPaused;
    private bool _tapSessionOpen;

    public PcmPlaybackEngine(AudioSinkBus bus, AudioTap tap)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(tap);
        _bus = bus;
        _tap = tap;
    }

    /// <summary>True while a source is loaded and not paused.</summary>
    public bool IsPlaying => _isPlaying && !_isPaused;

    /// <summary>True while a source is loaded, playing or paused.</summary>
    public bool IsActive => _isPlaying;

    public bool IsPaused => _isPaused;

    /// <summary>The position in milliseconds: where the source was opened, plus what has been handed to the bus since.</summary>
    public long TimeMs
    {
        get
        {
            var rate = Volatile.Read(ref _sampleRate);
            return Interlocked.Read(ref _baseMs) + (rate > 0 ? Interlocked.Read(ref _framesDelivered) * 1000 / rate : 0);
        }
    }

    /// <summary>Raised about four times a second from the pump thread with the position.</summary>
    public event Action<PlaybackSource, long>? TimeChanged;

    /// <summary>Raised after the source reached its end and the outputs have played it out.</summary>
    public event Action<PlaybackSource>? EndReached;

    /// <summary>Raised when the source could not be opened, or stopped early. Playback has ended.</summary>
    public event Action<PlaybackSource, string>? EncounteredError;

    /// <summary>
    /// Raised once per start or seek, from the pump thread, when the source has told how long
    /// the whole sound is: the length in milliseconds, and true when that length is a guess.
    /// A source with no length (a live stream) never raises it.
    /// </summary>
    public event Action<PlaybackSource, long, bool>? DurationKnown;

    /// <summary>True when the loaded source has positions to go to. False with nothing loaded.</summary>
    public bool CanSeek => _source is { CanSeek: true };

    /// <summary>
    /// Starts a source. What played before is stopped and dropped from the outputs.
    /// <paramref name="sound"/> is how this source is to sound; null plays it as it is.
    /// </summary>
    public void Play(PlaybackSource source, long startMs = 0, TrackSound? sound = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        lock (_lifecycle)
        {
            StopLocked();

            _source = source;
            _sound = sound ?? TrackSound.Plain;
            _bus.Sound = _sound;
            _isPaused = false;
            _resumeGate.Set();
            _tap.ResetAudioStartTracking();
            _isPlaying = true;

            StartPumpLocked(Math.Max(0, startMs));
        }
    }

    /// <summary>Changes how a source is to sound while it plays. Nothing happens when that source is not the one that is loaded.</summary>
    public void SetSound(PlaybackSource source, TrackSound sound)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sound);

        lock (_lifecycle)
        {
            if (ReferenceEquals(source, _source))
            {
                _sound = sound;
                _bus.Sound = sound;
            }
        }
    }

    public void Pause()
    {
        lock (_lifecycle)
        {
            if (!_isPlaying || _isPaused)
            {
                return;
            }

            _isPaused = true;
            _resumeGate.Reset();
            _bus.PauseAll();
            _tap.SetPaused(true);
        }
    }

    public void Resume()
    {
        lock (_lifecycle)
        {
            if (!_isPlaying || !_isPaused)
            {
                return;
            }

            _isPaused = false;
            _tap.SetPaused(false);
            _bus.ResumeAll();
            _resumeGate.Set();
        }
    }

    /// <summary>Goes to a position: the source is opened again there. Stays paused when it was paused.</summary>
    public void SeekMs(long ms)
    {
        lock (_lifecycle)
        {
            if (!_isPlaying || _source is not { CanSeek: true })
            {
                return;
            }

            KillPumpLocked();
            StartPumpLocked(Math.Max(0, ms));

            if (_isPaused)
            {
                // The new pump opens the source and waits at the gate; the sound starts on Resume.
                _resumeGate.Reset();
                _bus.PauseAll();
            }
        }
    }

    public void Stop()
    {
        lock (_lifecycle)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        if (_isPlaying || _pumpThread is not null)
        {
            KillPumpLocked();
        }

        EndTapSessionLocked();
        _isPlaying = false;
        _isPaused = false;
        _resumeGate.Set();
        _source = null;
    }

    private void EndTapSessionLocked()
    {
        if (_tapSessionOpen)
        {
            _tapSessionOpen = false;
            _tap.EndSession();
        }
    }

    private void StartPumpLocked(long startMs)
    {
        Interlocked.Exchange(ref _baseMs, startMs);
        Interlocked.Exchange(ref _framesDelivered, 0);

        _pumpCts = new CancellationTokenSource();
        var token = _pumpCts.Token;
        var session = ++_sessionId;
        var source = _source!;

        _pumpThread = new Thread(() => Pump(source, startMs, session, token))
        {
            IsBackground = true,
            Name = "PlaybackPump",
            Priority = ThreadPriority.AboveNormal,
        };
        _pumpThread.Start();
    }

    /// <summary>
    /// Ends the pump, waits for it, and leaves the outputs empty.
    ///
    /// The wait matters: the pump can be inside a write to the bus. A write that landed after
    /// the last flush would be heard as a piece of the old position at the new one. So the
    /// outputs are flushed twice: once at the start, which also lets a pump that waits for
    /// the outputs to play out go on at once, and once after the pump has ended.
    /// </summary>
    private void KillPumpLocked()
    {
        // The session number first: a pump whose read fails because its reader was closed
        // under it must find that it is no longer the session, and say nothing.
        _sessionId++;
        _pumpCts?.Cancel();

        var reader = _reader;
        _reader = null;
        reader?.Dispose();

        _bus.FlushAll();

        var pump = _pumpThread;
        _pumpThread = null;
        _pumpCts = null;

        // The pump never waits for the lifecycle lock (it asks for it in short tries), so
        // this cannot deadlock. The limit covers a source that is slow to open or to give up.
        if (pump is not null && pump != Thread.CurrentThread && !pump.Join(TimeSpan.FromSeconds(3)))
        {
            _log.Warning("The playback pump did not end in 3 seconds; going on without it");
        }

        _bus.FlushAll();
    }

    private void Pump(PlaybackSource source, long startMs, int session, CancellationToken token)
    {
        PcmReader? reader = null;
        try
        {
            // The thread that carries the sound asks the system for the top of the
            // user-space priority bands (macOS; nothing elsewhere), so background work is
            // far less likely to hold it up.
            ThreadQos.BumpToUserInteractive(_log);

            reader = source.Open(startMs);
            if (source.ReadAheadMs > 0)
            {
                reader = new ReadAheadReader(reader, source.ReadAheadMs, source.PrerollMs);
            }

            // Registered under the lock before the first read, so a stop that comes while the
            // source still waits for its first sound (a connect, a disc that spins up) finds
            // the reader and closes it, and that ends the wait.
            if (!Enter(token))
            {
                reader.Dispose();
                return;
            }

            try
            {
                if (session != _sessionId)
                {
                    reader.Dispose();
                    return;
                }

                _reader = reader;
            }
            finally
            {
                Monitor.Exit(_lifecycle);
            }

            // The format is the source's to tell, and some sources know it only when their
            // first sound is there. So the outputs are set up at the first sound, not before:
            // a source that never gives any leaves them as they were.
            var buffer = new byte[4096];
            var frameBytes = 0;
            var filled = 0;
            long lastTimeRaise = 0;
            var durationTold = false;

            while (!token.IsCancellationRequested)
            {
                _resumeGate.Wait(token);

                var read = reader.Read(buffer.AsSpan(filled));
                if (read <= 0)
                {
                    break;
                }

                filled += read;

                if (frameBytes == 0)
                {
                    if (!Enter(token))
                    {
                        return;
                    }

                    AudioFormat format;
                    try
                    {
                        if (session != _sessionId)
                        {
                            return;
                        }

                        format = reader.Format;
                        Volatile.Write(ref _sampleRate, format.SampleRate);
                        _bus.SetFormat(format);

                        if (!_tapSessionOpen)
                        {
                            _tapSessionOpen = true;
                            _tap.BeginSession(format);
                        }
                    }
                    finally
                    {
                        Monitor.Exit(_lifecycle);
                    }

                    _log.Information("Playback pump started: {Source} at {Ms} ms, {Rate} Hz {Bits}-bit", source.Describe(), startMs, format.SampleRate, format.BitsPerSample);

                    // About 50 ms of sound per read from here on, in whole frames.
                    frameBytes = format.BytesPerFrame;
                    var grown = new byte[Math.Max(filled, Math.Max(frameBytes, format.SampleRate / 20 * frameBytes))];
                    Array.Copy(buffer, grown, filled);
                    buffer = grown;
                }

                if (!durationTold && reader.DurationMs is { } duration)
                {
                    durationTold = true;
                    DurationKnown?.Invoke(source, duration, reader.DurationIsEstimate);
                }

                var whole = filled - (filled % frameBytes);
                if (whole == 0)
                {
                    continue;
                }

                // A stop or a seek between the read and here: this sound is of the old
                // position and must not reach the bus after the caller's flush.
                if (token.IsCancellationRequested)
                {
                    return;
                }

                var chunk = buffer.AsSpan(0, whole);
                var pts = TimeMs * 1000;
                _bus.Write(chunk);
                _tap.OnAudio(chunk, pts);
                Interlocked.Add(ref _framesDelivered, whole / frameBytes);

                filled -= whole;
                if (filled > 0)
                {
                    Array.Copy(buffer, whole, buffer, 0, filled);
                }

                var now = Environment.TickCount64;
                if (now - lastTimeRaise >= 250)
                {
                    lastTimeRaise = now;
                    TimeChanged?.Invoke(source, TimeMs);
                }
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            // The end of the sound, or a source that stopped early. Either way the outputs
            // play out what they hold before anybody is told it is over: what was decoded
            // before a break is sound the person is owed.
            var failure = reader.Failure;
            _bus.DrainAll();

            if (!Enter(token))
            {
                return;
            }

            try
            {
                if (session != _sessionId)
                {
                    return;
                }

                _reader = null;
                reader.Dispose();
                _isPlaying = false;
                _isPaused = false;
                EndTapSessionLocked();
            }
            finally
            {
                Monitor.Exit(_lifecycle);
            }

            if (failure is null)
            {
                TimeChanged?.Invoke(source, TimeMs);
                EndReached?.Invoke(source);
            }
            else
            {
                _log.Error("Playback of {Source} stopped early: {Failure}", source.Describe(), failure);
                EncounteredError?.Invoke(source, failure);
            }
        }
        catch (OperationCanceledException)
        {
            // A stop or a seek.
        }
        catch (Exception ex)
        {
            // A reader closed under its read by a stop or a seek fails here too; then this
            // pump is no longer the session and has nothing to say.
            if (session != _sessionId || token.IsCancellationRequested)
            {
                return;
            }

            _log.Error(ex, "Playback of {Source} failed", source.Describe());

            if (Enter(token))
            {
                try
                {
                    if (session == _sessionId)
                    {
                        _reader = null;
                        _isPlaying = false;
                        _isPaused = false;
                        EndTapSessionLocked();
                    }
                }
                finally
                {
                    Monitor.Exit(_lifecycle);
                }
            }

            reader?.Dispose();
            EncounteredError?.Invoke(source, ex.Message);
        }
    }

    /// <summary>
    /// Takes the lifecycle lock for the pump. A stop or a seek holds that lock while it waits
    /// for the pump to end, so the pump asks in short tries and gives up when it is cancelled.
    /// </summary>
    private bool Enter(CancellationToken token)
    {
        while (!Monitor.TryEnter(_lifecycle, 20))
        {
            if (token.IsCancellationRequested)
            {
                return false;
            }
        }

        if (token.IsCancellationRequested)
        {
            Monitor.Exit(_lifecycle);
            return false;
        }

        return true;
    }

    public void Dispose()
    {
        Stop();
        _resumeGate.Dispose();
    }
}
