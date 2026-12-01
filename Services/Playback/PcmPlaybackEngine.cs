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
/// <b>No gap:</b> a caller that knows what follows names it with <see cref="SetNext"/>. The
/// pump then goes from the last frame of one sound to the first frame of the next in one
/// stream. The outputs still hold the end of the old sound at that moment, so the change is
/// told (<see cref="NextStarted"/>) when they have played it. Until then the old source is
/// <see cref="Source"/>, and a seek goes to a place in it. Two sounds in different formats
/// cannot be one stream: the outputs play out the first, and open again for the second.
///
/// The engine feeds the shared <see cref="AudioTap"/>, so the level meter and the
/// visualizers see the same sound. Events are raised on the pump thread; a caller that
/// touches the window goes to the UI thread itself. Each event names the source it is of:
/// by the time a caller handles one on another thread, another source can be playing.
/// </summary>
public sealed class PcmPlaybackEngine : IDisposable
{
    private static readonly ILogger _log = Logging.For("PcmPlaybackEngine");

    /// <summary>
    /// How long the end of a sound waits for a next one that is not open yet. It is opened
    /// well before the end when the length is known, so this wait is for the rest: a file
    /// whose length was guessed too long, or one shorter than a decoder takes to start.
    /// </summary>
    private const int NextOpenLimitMs = 1000;

    /// <summary>Where a sound is: the place it was opened at, plus the frames handed to the bus since.</summary>
    private sealed record Clock(long BaseMs, int Rate, long Frames)
    {
        public long Ms => BaseMs + (Rate > 0 ? Frames * 1000 / Rate : 0);
    }

    private readonly AudioSinkBus _bus;
    private readonly AudioTap _tap;
    private readonly object _lifecycle = new();
    private readonly ManualResetEventSlim _resumeGate = new(initialState: true);

    private volatile PlaybackSource? _source;
    private TrackSound _sound = TrackSound.Plain;
    private PcmReader? _reader;
    private Thread? _pumpThread;
    private CancellationTokenSource? _pumpCts;
    private int _sessionId;

    // What follows the source. Changed under the lock; the pump also looks at it without.
    private volatile NextSound? _next;

    // The sound the pump has gone on to, from its first frame at the bus until the outputs
    // have played out the old one and the change is told. Null at all other times. While it
    // is set, _source, _sound and _clock are still those of the old sound.
    private NextSound? _joined;

    private volatile Clock _clock = new(0, 0, 0);
    private volatile bool _isPlaying;
    private volatile bool _isPaused;

    // The format the tap listens in, or null while it has no session.
    private AudioFormat? _tapFormat;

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

    /// <summary>
    /// The source that was played last, also after its end. Null after a stop. A next sound
    /// becomes it when <see cref="NextStarted"/> is raised.
    /// </summary>
    public PlaybackSource? Source => _source;

    /// <summary>The position in milliseconds: where the source was opened, plus what has been handed to the bus since.</summary>
    public long TimeMs => _clock.Ms;

    /// <summary>Raised about four times a second from the pump thread with the position.</summary>
    public event Action<PlaybackSource, long>? TimeChanged;

    /// <summary>Raised after the source reached its end and the outputs have played it out.</summary>
    public event Action<PlaybackSource>? EndReached;

    /// <summary>
    /// Raised when the engine has gone from a source (the first) to the one that was named
    /// to follow it (the second), and the outputs have played out the first. There is no
    /// <see cref="EndReached"/> for the first then: its end and this are one moment.
    /// </summary>
    public event Action<PlaybackSource, PlaybackSource>? NextStarted;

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
    /// Starts a source. What played before is stopped and dropped from the outputs, and so
    /// is what was to follow it. <paramref name="sound"/> is how this source is to sound;
    /// null plays it as it is.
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

    /// <summary>
    /// Names the source that follows <paramref name="current"/> with no gap, or with null
    /// that nothing does. It takes the place of one that was named before. A source is
    /// played once: name a new one each time, also to play the same file again.
    ///
    /// False, and nothing changes, when it is too late or not the moment:
    /// <paramref name="current"/> is not <see cref="Source"/>, it has ended, or the engine
    /// has already gone on to the next one and is about to tell so.
    /// </summary>
    public bool SetNext(PlaybackSource current, PlaybackSource? next, long startMs = 0, TrackSound? sound = null)
    {
        ArgumentNullException.ThrowIfNull(current);

        NextSound? dropped;
        lock (_lifecycle)
        {
            if (!_isPlaying || _joined is not null || !ReferenceEquals(current, _source))
            {
                return false;
            }

            dropped = _next;
            _next = next is null ? null : new NextSound(next, Math.Max(0, startMs), sound ?? TrackSound.Plain);
        }

        dropped?.Dispose();
        return true;
    }

    /// <summary>
    /// Changes how a source is to sound: at once for the one whose sound goes to the
    /// outputs, and from its first frame for the one that follows. Nothing happens for any
    /// other source.
    /// </summary>
    public void SetSound(PlaybackSource source, TrackSound sound)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sound);

        lock (_lifecycle)
        {
            if (_joined is { } joined && ReferenceEquals(source, joined.Source))
            {
                joined.Sound = sound;
                _bus.Sound = sound;
            }
            else if (_next is { } next && ReferenceEquals(source, next.Source))
            {
                next.Sound = sound;
            }
            else if (ReferenceEquals(source, _source))
            {
                _sound = sound;
                if (_joined is null)
                {
                    _bus.Sound = sound;
                }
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

    /// <summary>Goes to a position in <see cref="Source"/>: it is opened again there. Stays paused when it was paused.</summary>
    public void SeekMs(long ms)
    {
        lock (_lifecycle)
        {
            if (!_isPlaying || _source is not { CanSeek: true })
            {
                return;
            }

            KillPumpLocked();

            // What follows still follows. When the pump had gone on to it already, that is
            // taken back: the listener hears the old sound, and the seek is in that one. When
            // it was only open, it is closed, because its turn can be a whole track away now.
            if ((_joined ?? _next) is { } follows)
            {
                _joined = null;
                _next = new NextSound(follows.Source, follows.StartMs, follows.Sound);
                _bus.Sound = _sound;
                follows.Dispose();
            }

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

        _next?.Dispose();
        _next = null;
        _joined = null;

        EndTapSessionLocked();
        _isPlaying = false;
        _isPaused = false;
        _resumeGate.Set();
        _source = null;
    }

    private void EndTapSessionLocked()
    {
        if (_tapFormat is not null)
        {
            _tapFormat = null;
            _tap.EndSession();
        }
    }

    private void StartPumpLocked(long startMs)
    {
        _clock = new Clock(startMs, 0, 0);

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
        var clock = new Clock(startMs, 0, 0);
        try
        {
            // The thread that carries the sound asks the system for the top of the
            // user-space priority bands (macOS; nothing elsewhere), so background work is
            // far less likely to hold it up.
            ThreadQos.BumpToUserInteractive(_log);

            reader = source.OpenWithReadAhead(startMs);

            // Registered under the lock before the first read, so a stop that comes while the
            // source still waits for its first sound (a connect, a disc that spins up) finds
            // the reader and closes it, and that ends the wait.
            if (!Enter(session, token))
            {
                reader.Dispose();
                return;
            }

            _reader = reader;
            Monitor.Exit(_lifecycle);

            // The format is the source's to tell, and some sources know it only when their
            // first sound is there. So the outputs are set up at the first sound, not before:
            // a source that never gives any leaves them as they were.
            var format = default(AudioFormat);
            var buffer = new byte[4096];
            var frameBytes = 0;
            var filled = 0;
            long lastTimeRaise = 0;
            var durationTold = false;

            // How many frames of a joined sound the bus must have before the outputs have
            // played out the sound before it. Null when there is no change to tell.
            long? tellAtFrame = null;

            while (!token.IsCancellationRequested)
            {
                _resumeGate.Wait(token);

                var read = reader.Read(buffer.AsSpan(filled));
                if (read <= 0)
                {
                    // A sound that broke off is told as an error, and nothing follows it. A
                    // sound that was joined and is over before its start was told is too
                    // short for a third to be named: there is none then.
                    if (frameBytes > 0 && reader.Failure is null && Join(format, session, token, out var joined) is { } next)
                    {
                        reader.Dispose();
                        reader = next;
                        source = joined.Source;

                        // In one stream, the outputs still hold the old sound: what they hold
                        // now is what must be written before its last frame is heard.
                        tellAtFrame = joined.Format == format ? (long)(_bus.QueueDepth.TotalSeconds * format.SampleRate) : 0;

                        if (joined.Format != format)
                        {
                            format = joined.Format;
                            frameBytes = format.BytesPerFrame;
                            buffer = new byte[ReadSize(format)];
                        }

                        clock = new Clock(joined.StartMs, format.SampleRate, 0);
                        filled = 0;
                        lastTimeRaise = 0;
                        durationTold = false;
                        _log.Information("Playback goes on with {Source} at {Ms} ms, {Rate} Hz {Bits}-bit", source.Describe(), joined.StartMs, format.SampleRate, format.BitsPerSample);
                        continue;
                    }

                    break;
                }

                filled += read;

                if (frameBytes == 0)
                {
                    if (!Enter(session, token))
                    {
                        return;
                    }

                    try
                    {
                        format = reader.Format;
                        SetUpOutputsLocked(format);
                    }
                    finally
                    {
                        Monitor.Exit(_lifecycle);
                    }

                    _log.Information("Playback pump started: {Source} at {Ms} ms, {Rate} Hz {Bits}-bit", source.Describe(), startMs, format.SampleRate, format.BitsPerSample);

                    // About 50 ms of sound per read from here on, in whole frames.
                    frameBytes = format.BytesPerFrame;
                    clock = clock with { Rate = format.SampleRate };
                    var grown = new byte[Math.Max(filled, ReadSize(format))];
                    Array.Copy(buffer, grown, filled);
                    buffer = grown;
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
                _bus.Write(chunk);
                _tap.OnAudio(chunk, clock.Ms * 1000);
                clock = clock with { Frames = clock.Frames + (whole / frameBytes) };

                filled -= whole;
                if (filled > 0)
                {
                    Array.Copy(buffer, whole, buffer, 0, filled);
                }

                if (tellAtFrame is { } due)
                {
                    if (clock.Frames < due)
                    {
                        continue;
                    }

                    tellAtFrame = null;
                    if (!TellJoined(clock, session, token))
                    {
                        return;
                    }
                }

                _clock = clock;

                var length = reader.DurationMs;
                if (!durationTold && length is { } duration)
                {
                    durationTold = true;
                    DurationKnown?.Invoke(source, duration, reader.DurationIsEstimate);
                }

                if (_next is { } upcoming && length - clock.Ms <= upcoming.Source.OpenAheadMs)
                {
                    upcoming.BeginOpen();
                }

                var now = Environment.TickCount64;
                if (now - lastTimeRaise >= 250)
                {
                    lastTimeRaise = now;
                    TimeChanged?.Invoke(source, clock.Ms);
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

            if (!TellJoined(clock, session, token) || !End(session, token))
            {
                return;
            }

            reader.Dispose();

            if (failure is null)
            {
                TimeChanged?.Invoke(source, clock.Ms);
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
            reader?.Dispose();
            if (!TellJoined(clock, session, token) || !End(session, token))
            {
                return;
            }

            _log.Error(ex, "Playback of {Source} failed", source.Describe());
            EncounteredError?.Invoke(source, ex.Message);
        }
    }

    /// <summary>About 50 ms of sound, in whole frames.</summary>
    private static int ReadSize(AudioFormat format) => Math.Max(1, format.SampleRate / 20) * format.BytesPerFrame;

    private void SetUpOutputsLocked(AudioFormat format)
    {
        _bus.SetFormat(format);

        if (_tapFormat != format)
        {
            _tapFormat = format;
            _tap.BeginSession(format);
        }
    }

    /// <summary>
    /// Goes on to the sound that was named to follow. Returns its reader when the next write
    /// to the bus is to be that sound's first frame, with the outputs, the meter and the way
    /// it sounds set for it. Null when nothing follows, or it cannot be played: the sound
    /// that plays then ends as if it were the last, and whoever starts the next one the
    /// plain way is told why it fails.
    /// </summary>
    private PcmReader? Join(AudioFormat format, int session, CancellationToken token, out NextSound joined)
    {
        joined = null!;

        while (!token.IsCancellationRequested && _next is { } next)
        {
            next.BeginOpen();
            if (!next.WaitUntilOpen(0, token))
            {
                // The outputs go on with the last piece of the old sound while this waits.
                // Held back until the next sound is there, it would be heard after a hole.
                _bus.WriteTail();
                if (!next.WaitUntilOpen(NextOpenLimitMs, token))
                {
                    if (ReferenceEquals(next, _next))
                    {
                        return null;
                    }

                    // Another one was named meanwhile.
                    continue;
                }
            }

            // Every frame that is already at the bus belongs to the old sound. It must not
            // be held there when the next one is in another format or is to sound different.
            if (next.Format != format)
            {
                _bus.DrainAll();
            }
            else if (next.Sound != _sound)
            {
                _bus.WriteTail();
            }

            if (!Enter(session, token))
            {
                return null;
            }

            try
            {
                if (!ReferenceEquals(next, _next) || next.Take() is not { } reader)
                {
                    continue;
                }

                _next = null;
                _joined = next;
                _reader = reader;
                _bus.Sound = next.Sound;

                // In the same format nothing is set up again: that would break the stream.
                if (next.Format != format)
                {
                    SetUpOutputsLocked(next.Format);
                }

                joined = next;
                return reader;
            }
            finally
            {
                Monitor.Exit(_lifecycle);
            }
        }

        return null;
    }

    /// <summary>
    /// The outputs have played out the old sound: the joined one is the source from here,
    /// and that is told. Nothing happens when there is no joined sound. False when this pump
    /// is no longer the one that plays.
    /// </summary>
    private bool TellJoined(Clock clock, int session, CancellationToken token)
    {
        if (!Enter(session, token))
        {
            return false;
        }

        PlaybackSource ended;
        PlaybackSource started;
        try
        {
            if (_joined is not { } joined)
            {
                return true;
            }

            ended = _source!;
            started = joined.Source;
            _source = started;
            _sound = joined.Sound;
            _clock = clock;
            _joined = null;
        }
        finally
        {
            Monitor.Exit(_lifecycle);
        }

        NextStarted?.Invoke(ended, started);
        return true;
    }

    /// <summary>Playback is over, at an end or with an error. False when this pump is no longer the one that plays.</summary>
    private bool End(int session, CancellationToken token)
    {
        if (!Enter(session, token))
        {
            return false;
        }

        NextSound? unused;
        try
        {
            unused = _next;
            _next = null;
            _reader = null;
            _isPlaying = false;
            _isPaused = false;
            EndTapSessionLocked();
        }
        finally
        {
            Monitor.Exit(_lifecycle);
        }

        // Before the end is told: whoever starts the next sound may need the same drive.
        unused?.Dispose();
        return true;
    }

    /// <summary>
    /// Takes the lifecycle lock for the pump of <paramref name="session"/>. A stop or a seek
    /// holds that lock while it waits for the pump to end, so the pump asks in short tries
    /// and gives up when it is cancelled or is no longer the session. The caller gives the
    /// lock back when this is true.
    /// </summary>
    private bool Enter(int session, CancellationToken token)
    {
        while (!Monitor.TryEnter(_lifecycle, 20))
        {
            if (token.IsCancellationRequested)
            {
                return false;
            }
        }

        if (token.IsCancellationRequested || session != _sessionId)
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
