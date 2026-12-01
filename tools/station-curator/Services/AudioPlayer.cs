// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Threading;

using OrgZ.Services;
using OrgZ.Services.AudioOutput;
using OrgZ.Services.AudioVisualization;

namespace OrgZ.StationCurator.Services;

/// <summary>
/// One-shot preview player for auditioning streams, single-connection like the main app:
/// a <see cref="StreamSession"/> owns the one upstream pull (ICY de-interleave or HLS
/// client) and its clean audio feeds the same engine the app plays with, into the system's
/// default output. Titles ride the same bytes, and the session's settled facts double as a
/// free health probe for the audition (<see cref="FactsSettled"/>): every listen IS a
/// probe, off the same connection.
/// </summary>
public sealed class AudioPlayer : IDisposable
{
    private const int ReadAheadMs = 3000;   // the main app's radio default

    private readonly AudioOutputManager? _output;
    private readonly AudioTap? _tap;
    private readonly PcmPlaybackEngine? _engine;

    private StreamSession? _session;

    // The source the engine plays now: an event of any other is of a station that was left.
    private PlaybackSource? _source;

    // Generation counter: a Play() issued while a previous connect is still resolving
    // supersedes it - the stale session lands, sees a newer request, and disposes itself.
    private int _playRequest;

    public bool IsAvailable { get; }
    public string? UnavailableReason { get; }

    /// <summary>Raised with "opening" / "playing" / "stopped" / "error" / "ended", on any thread.</summary>
    public event Action<string>? StateChanged;

    /// <summary>Raised with the stream's live now-playing title, on any thread; null when playback moves on or stops, and in an ad or talk break.</summary>
    public event Action<string?>? NowPlayingChanged;

    /// <summary>The audition's free probe: raised once per Play with the session's facts - live measurements on success, the failure detail otherwise. No second connection anywhere.</summary>
    public event Action<StreamFacts>? FactsSettled;

    public AudioPlayer()
    {
        if (!FfmpegSource.IsAvailable)
        {
            UnavailableReason = "no ffmpeg program was found";
            return;
        }

        try
        {
            _output = new AudioOutputManager();
            _output.SelectDefaultOutput();
            _tap = new AudioTap(_output.Bus);
            _tap.AudioStarted += () => StateChanged?.Invoke("playing");

            _engine = new PcmPlaybackEngine(_output.Bus, _tap);
            _engine.EndReached += source => Finish(source, "ended");
            _engine.EncounteredError += (source, _) => Finish(source, "error");
            IsAvailable = true;
        }
        catch (Exception ex)
        {
            UnavailableReason = ex.Message;
        }
    }

    /// <summary>A dead stream closes our upstream too.</summary>
    private void Finish(PlaybackSource source, string state) => Dispatcher.UIThread.Post(() =>
    {
        if (ReferenceEquals(source, _source))
        {
            CloseSession();
            StateChanged?.Invoke(state);
        }
    });

    public void Play(string url)
    {
        if (_engine == null)
        {
            return;
        }
        var request = ++_playRequest;
        StateChanged?.Invoke("opening");
        _ = ConnectAndPlayAsync(url, request);
    }

    private async Task ConnectAndPlayAsync(string url, int request)
    {
        var session = await StreamSession.ConnectAsync(url, CancellationToken.None);
        Dispatcher.UIThread.Post(() =>
        {
            if (request != _playRequest)
            {
                session.Dispose(); // superseded while connecting
                return;
            }
            if (!session.IsLive)
            {
                FactsSettled?.Invoke(session.Facts); // a dead station is a probe result too
                session.Dispose();
                StateChanged?.Invoke("error");
                return;
            }
            StartPlayback(session);
        });
    }

    private void StartPlayback(StreamSession session)
    {
        // The engine stops before the old station's connection closes: the end of its bytes
        // must not be told as the end of a stream.
        _engine!.Stop();
        CloseSession();
        NowPlayingChanged?.Invoke(null);

        // Subscribe before the pump starts: measured facts can settle within the first
        // seconds of audio, and the audition must not miss them.
        session.FactsSettled += () => FactsSettled?.Invoke(session.Facts);

        _session = session;
        _source = FfmpegSource.ForLive(session.StartPumping(), ReadAheadMs);
        _engine.Play(_source);

        // Guarded against station switches: a title that lands after this session was
        // replaced must not be shown for its successor. (The curator has no art surface, so
        // per-track artwork is ignored here.)
        session.NowPlayingChanged += nowPlaying => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_session, session))
            {
                NowPlayingChanged?.Invoke(nowPlaying?.Title);
            }
        });

        // A fast station can deliver its first title before the subscription above ran.
        if (session.Facts.LiveTitle is { } earlyTitle)
        {
            NowPlayingChanged?.Invoke(earlyTitle);
        }
    }

    public void Stop()
    {
        _playRequest++;        // supersede any connect in flight
        _source = null;
        _engine?.Stop();
        CloseSession();
        NowPlayingChanged?.Invoke(null);
        StateChanged?.Invoke("stopped");
    }

    private void CloseSession()
    {
        var session = _session;
        _session = null;
        session?.Dispose();
    }

    public void Dispose()
    {
        _source = null;
        _engine?.Dispose();
        CloseSession();
        _tap?.Dispose();
        _output?.Dispose();
    }
}
