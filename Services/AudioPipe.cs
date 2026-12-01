// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Collections.Concurrent;

namespace OrgZ.Services;

/// <summary>
/// Bounded in-process audio conduit between a <see cref="StreamSession"/> pump and the decoder.
/// The pump writes clean audio chunks; <see cref="FfmpegSource.ForLive"/> feeds them on.
/// The bound (~1 MB ≈ a minute of 128 kbps) gives the pump natural backpressure: when the
/// decoder stops consuming, writes block, and upstream slows via TCP flow control instead of the
/// session buffering the station forever.
/// </summary>
public sealed class AudioPipe
{
    private readonly BlockingCollection<byte[]> _chunks = new(boundedCapacity: 256);
    private long _totalWritten;

    public long TotalWritten => Interlocked.Read(ref _totalWritten);
    public bool IsCompleted => _chunks.IsAddingCompleted;

    /// <summary>Blocks when the pipe is full. Returns false once the pipe is completed or cancelled - the pump should stop.</summary>
    public bool Write(byte[] chunk, CancellationToken ct)
    {
        try
        {
            _chunks.Add(chunk, ct);
            Interlocked.Add(ref _totalWritten, chunk.Length);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>Marks end-of-stream; blocked and future reads drain the queue then report EOF.</summary>
    public void Complete()
    {
        try
        {
            _chunks.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
            // Raced a dispose - same outcome.
        }
    }

    /// <summary>Blocking read with timeout; false with a null chunk means "nothing yet", false with IsCompleted means EOF.</summary>
    public bool TryRead(out byte[]? chunk, int millisecondsTimeout)
    {
        try
        {
            return _chunks.TryTake(out chunk, millisecondsTimeout);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            chunk = null;
            return false;
        }
    }
}
