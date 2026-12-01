// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using OrgZ.Services.AudioOutput;

namespace OrgZ.Services;

/// <summary>
/// Keeps sound decoded ahead of the output. A thread of its own reads the inner reader into
/// a store with a limit; the engine takes from the store. A source that stalls for a moment
/// (a network, a disc drive) is then not heard as long as the store holds sound.
///
/// At the start, and each time the store ran dry before the end, nothing is given until the
/// store holds the pre-roll amount, the sound has ended, or the pre-roll time has passed:
/// whichever is first. A stream that comes as fast as it plays can never fill the store
/// faster than time goes, so the time limit is what keeps its start from waiting for ever.
/// </summary>
internal sealed class ReadAheadReader : PcmReader
{
    private const int BlockBytes = 16 * 1024;

    private readonly PcmReader _inner;
    private readonly int _capacityMs;
    private readonly int _prerollMs;
    private readonly object _gate = new();
    private readonly Queue<(byte[] Data, int Length)> _blocks = new();
    private readonly Stack<byte[]> _spare = new();
    private readonly Thread _thread;

    private byte[]? _current;
    private int _currentAt;
    private int _currentLength;

    private long _held;
    private long _capacityBytes = BlockBytes * 4;
    private long _prerollBytes = long.MaxValue;
    private bool _formatKnown;
    private bool _ended;
    private bool _disposed;
    private Exception? _fault;

    private bool _filling = true;
    private long _fillingSince = -1;

    public ReadAheadReader(PcmReader inner, int capacityMs, int prerollMs)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityMs);
        ArgumentOutOfRangeException.ThrowIfNegative(prerollMs);

        _inner = inner;
        _capacityMs = capacityMs;
        _prerollMs = Math.Min(prerollMs, capacityMs);

        _thread = new Thread(Fill)
        {
            IsBackground = true,
            Name = "PlaybackReadAhead",
        };
        _thread.Start();
    }

    public override AudioFormat Format => _inner.Format;

    public override string? Failure => _inner.Failure;

    public override long? DurationMs => _inner.DurationMs;

    public override bool DurationIsEstimate => _inner.DurationIsEstimate;

    /// <summary>The sound that is held now, in bytes. For tests.</summary>
    internal long HeldBytes
    {
        get
        {
            lock (_gate)
            {
                return _held;
            }
        }
    }

    private void Fill()
    {
        try
        {
            while (true)
            {
                byte[] block;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    block = _spare.Count > 0 ? _spare.Pop() : new byte[BlockBytes];
                }

                var read = _inner.Read(block);

                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (read <= 0)
                    {
                        _ended = true;
                        Monitor.PulseAll(_gate);
                        return;
                    }

                    if (!_formatKnown)
                    {
                        // The inner reader knows its format now: it has given bytes.
                        long bytesPerSecond = _inner.Format.BytesPerSecond;
                        _capacityBytes = Math.Max(BlockBytes * 2, bytesPerSecond * _capacityMs / 1000);
                        _prerollBytes = Math.Min(_capacityBytes, bytesPerSecond * _prerollMs / 1000);
                        _formatKnown = true;
                    }

                    _blocks.Enqueue((block, read));
                    _held += read;
                    Monitor.PulseAll(_gate);

                    while (_held >= _capacityBytes && !_disposed)
                    {
                        Monitor.Wait(_gate);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                // A reader closed under its read by Dispose fails here too; that is not a fault.
                if (!_disposed)
                {
                    _fault = ex;
                }
                _ended = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        lock (_gate)
        {
            if (_fillingSince < 0)
            {
                _fillingSince = Stopwatch.GetTimestamp();
            }

            while (true)
            {
                if (_disposed)
                {
                    return 0;
                }

                if (_held > 0)
                {
                    if (!_filling
                        || _ended
                        || _held >= _prerollBytes
                        || Stopwatch.GetElapsedTime(_fillingSince).TotalMilliseconds >= _prerollMs)
                    {
                        _filling = false;
                        break;
                    }
                }
                else if (_ended)
                {
                    if (_fault is not null)
                    {
                        throw new IOException(_fault.Message, _fault);
                    }
                    return 0;
                }
                else if (!_filling)
                {
                    // Ran dry before the end: fill again before the sound goes on, so a slow
                    // source gives one gap and not a stutter.
                    _filling = true;
                    _fillingSince = Stopwatch.GetTimestamp();
                }

                Monitor.Wait(_gate, 20);
            }

            var given = 0;
            while (given < buffer.Length)
            {
                if (_current is null)
                {
                    if (_blocks.Count == 0)
                    {
                        break;
                    }
                    (_current, _currentLength) = _blocks.Dequeue();
                    _currentAt = 0;
                }

                var take = Math.Min(buffer.Length - given, _currentLength - _currentAt);
                _current.AsSpan(_currentAt, take).CopyTo(buffer[given..]);
                _currentAt += take;
                given += take;

                if (_currentAt >= _currentLength)
                {
                    if (_spare.Count < 8)
                    {
                        _spare.Push(_current);
                    }
                    _current = null;
                }
            }

            _held -= given;
            Monitor.PulseAll(_gate);
            return given;
        }
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            Monitor.PulseAll(_gate);
        }

        // Closing the inner reader ends a read that waits in the filling thread.
        _inner.Dispose();

        if (_thread != Thread.CurrentThread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }
    }
}
