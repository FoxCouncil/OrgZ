// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using OrgZ.Services.AudioOutput;

namespace OrgZ.PlaybackLab;

/// <summary>
/// An output that plays nothing. It keeps what it is given and the time each write came, so
/// the lab can say when the first sound of a play or a seek reached the output, and what
/// that sound was. It is not a clock: the bus keeps real time, as it does with no device.
/// </summary>
internal sealed class TimingSink : IAudioSink
{
    private readonly object _gate = new();
    private readonly MemoryStream _pcm = new();
    private readonly MemoryStream _sinceArm = new();
    private long _armedAt;
    private long _firstWriteAt;
    private long _lastWriteAt;

    public string Id => "lab";
    public string DisplayName => "Lab";
    public AudioFormat? CurrentFormat { get; private set; }
    public float Volume { get; set; } = 1f;
    public bool IsMuted { get; set; }
    public bool IsOpen => CurrentFormat.HasValue;
    public bool ProvidesClock => false;

    public int Flushes { get; private set; }

    /// <summary>Forgets what was heard and starts the wait for the next first write.</summary>
    public void Arm()
    {
        lock (_gate)
        {
            _pcm.SetLength(0);
            _sinceArm.SetLength(0);
            _armedAt = Stopwatch.GetTimestamp();
            _firstWriteAt = 0;
            _lastWriteAt = 0;
        }
    }

    /// <summary>
    /// Milliseconds from <see cref="Arm"/> to the first write, or null when none came in time.
    /// For a seek, <paramref name="afterFlushes"/> is the flush count before the seek: a write
    /// counts only after the output was flushed, so sound from before the seek is not taken.
    /// </summary>
    public double? WaitForFirstWrite(TimeSpan limit, int afterFlushes = -1)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < limit)
        {
            lock (_gate)
            {
                if (_firstWriteAt != 0 && Flushes > afterFlushes)
                {
                    return Stopwatch.GetElapsedTime(_armedAt, _firstWriteAt).TotalMilliseconds;
                }
            }
            Thread.Sleep(1);
        }
        return null;
    }

    /// <summary>Milliseconds since the last write.</summary>
    public double SinceLastWrite
    {
        get
        {
            lock (_gate)
            {
                return _lastWriteAt == 0 ? double.MaxValue : Stopwatch.GetElapsedTime(_lastWriteAt).TotalMilliseconds;
            }
        }
    }

    public long LastWriteAt
    {
        get
        {
            lock (_gate)
            {
                return _lastWriteAt;
            }
        }
    }

    public long FirstWriteAt
    {
        get
        {
            lock (_gate)
            {
                return _firstWriteAt;
            }
        }
    }

    /// <summary>What came since the last flush (or since Arm, when there was no flush).</summary>
    public byte[] Pcm()
    {
        lock (_gate)
        {
            return _pcm.ToArray();
        }
    }

    /// <summary>Everything that came since Arm. A flush does not empty it: libVLC flushes at the end of a file.</summary>
    public byte[] PcmSinceArm()
    {
        lock (_gate)
        {
            return _sinceArm.ToArray();
        }
    }

    public long Length
    {
        get
        {
            lock (_gate)
            {
                return _pcm.Length;
            }
        }
    }

    public void Open(AudioFormat format) => CurrentFormat = format;

    public void Close() => CurrentFormat = null;

    public void Write(ReadOnlySpan<byte> pcm)
    {
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            if (_firstWriteAt == 0)
            {
                _firstWriteAt = now;
            }
            _lastWriteAt = now;
            _pcm.Write(pcm);
            _sinceArm.Write(pcm);
        }
    }

    public void Pause()
    {
    }

    public void Resume()
    {
    }

    /// <summary>What comes after a flush is new sound: the count of what was heard starts again.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            Flushes++;
            _pcm.SetLength(0);
            _firstWriteAt = 0;
        }
    }

    public void Drain()
    {
    }

    public void Dispose() => Close();
}
