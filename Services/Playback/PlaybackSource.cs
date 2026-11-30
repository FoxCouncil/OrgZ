// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.AudioOutput;

namespace OrgZ.Services;

/// <summary>
/// Something the playback engine can play: a file, an address, a stream of bytes, a track
/// of a disc. It can be opened at a position; what it gives then is PCM (see
/// <see cref="PcmReader"/>). A seek closes the reader and opens the source again at the new
/// position.
/// </summary>
public abstract class PlaybackSource
{
    /// <summary>
    /// Opens the sound at <paramref name="startMs"/>. Can take time (a process start, a disc
    /// that spins up), so the engine calls it on its own thread. Throws when the source
    /// cannot be opened; the message is what the person is told.
    /// </summary>
    public abstract PcmReader Open(long startMs);

    /// <summary>False for a source with no positions: a live stream. A seek on it does nothing.</summary>
    public virtual bool CanSeek => true;

    /// <summary>A short name for the log.</summary>
    public abstract string Describe();
}

/// <summary>
/// The sound of an opened <see cref="PlaybackSource"/>: interleaved signed PCM, little-endian,
/// in one format from the first byte to the last.
/// </summary>
public abstract class PcmReader : IDisposable
{
    public abstract AudioFormat Format { get; }

    /// <summary>
    /// Reads up to <paramref name="buffer"/>.Length bytes; waits for at least one. 0 is the
    /// end of the sound. After <see cref="Dispose"/>, a call that waits returns or throws at once.
    /// </summary>
    public abstract int Read(Span<byte> buffer);

    /// <summary>
    /// After <see cref="Read"/> gave 0: null when that was the true end of the sound, else
    /// why the sound stopped early (a decoder that failed, a disc that could not be read).
    /// </summary>
    public virtual string? Failure => null;

    public abstract void Dispose();
}
