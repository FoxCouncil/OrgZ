// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.AudioOutput;
using Serilog;

namespace OrgZ.Services;

/// <summary>
/// The sound that is to follow the one that plays, with nothing between the two.
///
/// It is named as soon as it is known and opened only near the end of what plays: an opened
/// one holds a decoder and its file, and what comes next can still change. It is opened on
/// a thread of its own, because an open can take longer than the output has sound for. It
/// counts as open when its first sound is there, so the engine never starts on a source
/// that turns out to give none.
/// </summary>
internal sealed class NextSound : IDisposable
{
    private static readonly ILogger _log = Logging.For("NextSound");

    private readonly object _gate = new();
    private Thread? _thread;
    private PcmReader? _reader;
    private byte[] _first = [];
    private bool _open;
    private bool _failed;
    private bool _disposed;

    public NextSound(PlaybackSource source, long startMs, TrackSound sound)
    {
        Source = source;
        StartMs = startMs;
        Sound = sound;
    }

    public PlaybackSource Source { get; }

    public long StartMs { get; }

    /// <summary>How it is to sound. The engine reads and changes it under its own lock.</summary>
    public TrackSound Sound { get; set; }

    /// <summary>The format of its sound. Known when it is open.</summary>
    public AudioFormat Format { get; private set; }

    /// <summary>Starts to open the source. Only the first call does anything.</summary>
    public void BeginOpen()
    {
        lock (_gate)
        {
            if (_thread is not null || _disposed)
            {
                return;
            }

            _thread = new Thread(Open)
            {
                IsBackground = true,
                Name = "PlaybackNext",
            };
            _thread.Start();
        }
    }

    private void Open()
    {
        PcmReader? reader = null;
        string? failure = null;
        try
        {
            reader = Source.OpenWithReadAhead(StartMs);

            // Known to Dispose before the first read, so a close ends a read that waits.
            lock (_gate)
            {
                if (!_disposed)
                {
                    _reader = reader;
                }
            }

            if (_reader is not null)
            {
                var first = new byte[4096];
                var read = reader.Read(first);

                lock (_gate)
                {
                    if (read > 0 && !_disposed)
                    {
                        _first = first[..read];
                        Format = reader.Format;
                        _open = true;
                        Monitor.PulseAll(_gate);
                        return;
                    }
                }

                failure = reader.Failure ?? "it has no sound";
            }
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }

        // Not open: closed meanwhile, or it cannot be played. The engine then ends as if
        // nothing followed, and whoever starts this source the plain way is told why it fails.
        bool report;
        lock (_gate)
        {
            report = !_disposed;
            _failed = true;
            _reader = null;
            Monitor.PulseAll(_gate);
        }

        reader?.Dispose();
        if (report)
        {
            _log.Information("The next sound, {Source}, could not be opened ahead of time: {Failure}", Source.Describe(), failure);
        }
    }

    /// <summary>
    /// Waits until the source is open or cannot be opened, for no longer than
    /// <paramref name="limitMs"/>. True when it is open.
    /// </summary>
    public bool WaitUntilOpen(int limitMs, CancellationToken token)
    {
        var until = Environment.TickCount64 + limitMs;
        lock (_gate)
        {
            while (!_open && !_failed && !_disposed && !token.IsCancellationRequested)
            {
                var left = until - Environment.TickCount64;
                if (left <= 0)
                {
                    break;
                }
                Monitor.Wait(_gate, (int)Math.Min(left, 20));
            }

            return _open && !_disposed;
        }
    }

    /// <summary>Hands the opened sound over, from its first byte: from here it is the caller's to close. Null when it is not open.</summary>
    public PcmReader? Take()
    {
        lock (_gate)
        {
            if (!_open || _disposed || _reader is not { } reader)
            {
                return null;
            }

            _disposed = true;
            _reader = null;
            return new TakenReader(reader, _first);
        }
    }

    /// <summary>Closes what was opened, and waits for an open that is under way.</summary>
    public void Dispose()
    {
        PcmReader? reader;
        Thread? thread;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            reader = _reader;
            _reader = null;
            thread = _thread;
            Monitor.PulseAll(_gate);
        }

        reader?.Dispose();

        // A disc drive must be free when a stop comes back. The limit covers a source that
        // is slow to open; it closes itself when it is done.
        if (thread is not null && thread != Thread.CurrentThread && !thread.Join(TimeSpan.FromSeconds(2)))
        {
            _log.Warning("The next sound, {Source}, was still opening when it was closed", Source.Describe());
        }
    }

    /// <summary>The bytes that were read to know that there is sound, then the rest of it.</summary>
    private sealed class TakenReader(PcmReader inner, byte[] first) : PcmReader
    {
        private int _at;

        public override AudioFormat Format => inner.Format;

        public override string? Failure => inner.Failure;

        public override long? DurationMs => inner.DurationMs;

        public override bool DurationIsEstimate => inner.DurationIsEstimate;

        public override int Read(Span<byte> buffer)
        {
            if (_at >= first.Length)
            {
                return inner.Read(buffer);
            }

            var give = Math.Min(buffer.Length, first.Length - _at);
            first.AsSpan(_at, give).CopyTo(buffer);
            _at += give;
            return give;
        }

        public override void Dispose() => inner.Dispose();
    }
}
