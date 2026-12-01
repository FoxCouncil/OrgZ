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
    /// Opens the sound at <paramref name="startMs"/>. Returns as soon as the reader exists:
    /// the wait for the first sound is in <see cref="PcmReader.Read"/>, where a stop can end
    /// it. Throws when the source cannot be opened at all; the message is what the person
    /// is told.
    /// </summary>
    public abstract PcmReader Open(long startMs);

    /// <summary>False for a source with no positions: a live stream. A seek on it does nothing.</summary>
    public virtual bool CanSeek => true;

    /// <summary>
    /// How much sound the engine keeps decoded ahead of the output, in milliseconds. 0 for
    /// none: a file on a disk is there when it is asked for. A source that comes over a
    /// network or from a disc drive gives a number, so a short stall is not heard.
    /// </summary>
    public virtual int ReadAheadMs => 0;

    /// <summary>
    /// How much of <see cref="ReadAheadMs"/> must be there before the sound starts, and
    /// before it starts again after it ran dry. The wait is never longer than this many
    /// milliseconds of time.
    /// </summary>
    public virtual int PrerollMs => Math.Min(ReadAheadMs, 300);

    /// <summary>
    /// How long before the end of the sound that plays this source is opened when it is the
    /// next one, in milliseconds. Long enough for a disk that has to spin up or a server
    /// that has to be reached.
    /// </summary>
    public virtual int OpenAheadMs => 10_000;

    /// <summary>A short name for the log.</summary>
    public abstract string Describe();

    /// <summary>Opens the sound the way the engine reads it: with the read-ahead the source asks for.</summary>
    internal PcmReader OpenWithReadAhead(long startMs)
    {
        var reader = Open(startMs);
        return ReadAheadMs > 0 ? new ReadAheadReader(reader, ReadAheadMs, PrerollMs) : reader;
    }
}

/// <summary>
/// The sound of an opened <see cref="PlaybackSource"/>: interleaved signed PCM, little-endian,
/// in one format from the first byte to the last.
/// </summary>
public abstract class PcmReader : IDisposable
{
    /// <summary>
    /// The format of the sound. A reader that learns it from the sound itself knows it from
    /// the moment <see cref="Read"/> has given bytes; read it after that, not before.
    /// </summary>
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

    /// <summary>
    /// The length of the whole sound in milliseconds, from its start and not from where it
    /// was opened, when the reader has learned it. Null while it is not known, and for a
    /// sound with no length.
    /// </summary>
    public virtual long? DurationMs => null;

    /// <summary>True when <see cref="DurationMs"/> is a guess (worked out from the bit rate), not a measure.</summary>
    public virtual bool DurationIsEstimate => false;

    public abstract void Dispose();
}
