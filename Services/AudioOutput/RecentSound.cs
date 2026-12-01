// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Services.AudioOutput;

/// <summary>
/// The last sound that was written to an output, up to a limit. An output whose sound
/// service has no pause drops what the service still holds when it is paused, and takes the
/// same sound from here to write it again at the resume. Not thread-safe.
/// </summary>
/// <param name="capacity">How many bytes are kept.</param>
internal sealed class RecentSound(int capacity)
{
    private readonly byte[] _ring = new byte[capacity];

    // Where the next byte goes: the newest one is before it.
    private int _at;
    private int _count;

    public void Clear()
    {
        _at = 0;
        _count = 0;
    }

    public void Write(ReadOnlySpan<byte> written)
    {
        if (_ring.Length == 0)
        {
            return;
        }

        if (written.Length > _ring.Length)
        {
            written = written[^_ring.Length..];
        }

        var first = Math.Min(written.Length, _ring.Length - _at);
        written[..first].CopyTo(_ring.AsSpan(_at));
        written[first..].CopyTo(_ring);
        _at = (_at + written.Length) % _ring.Length;
        _count = Math.Min(_ring.Length, _count + written.Length);
    }

    /// <summary>The last <paramref name="count"/> bytes that were written, oldest first; fewer when fewer are kept.</summary>
    public byte[] Last(int count)
    {
        count = Math.Clamp(count, 0, _count);
        var bytes = new byte[count];
        if (count == 0)
        {
            return bytes;
        }

        var start = (_at - count + _ring.Length) % _ring.Length;
        var first = Math.Min(count, _ring.Length - start);
        _ring.AsSpan(start, first).CopyTo(bytes);
        _ring.AsSpan(0, count - first).CopyTo(bytes.AsSpan(first));
        return bytes;
    }
}
