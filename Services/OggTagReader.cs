// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using System.Text;

namespace OrgZ.Services;

/// <summary>What an Ogg stream says about the track that starts in it. Any part can be missing.</summary>
public sealed record OggTags(string? Title, string? Artist, byte[]? Picture)
{
    /// <summary>The track as stations write it in one line: "Artist - Title", or the title alone; null with no title.</summary>
    public string? DisplayTitle => string.IsNullOrWhiteSpace(Title) ? null : string.IsNullOrWhiteSpace(Artist) ? Title.Trim() : $"{Artist.Trim()} - {Title.Trim()}";
}

/// <summary>
/// Reads the tags out of an Ogg radio stream (Vorbis, Opus, FLAC in Ogg) as its bytes pass by
/// on their way to the decoder. An Ogg station names no tracks on the side as an MP3 station
/// does: it starts a new stream inside the stream at each track, and the headers at that
/// start hold the title, the artist and often a picture.
///
/// The bytes come from the network in pieces of any size, can start anywhere, and can be
/// damaged, so nothing in them is trusted: each length is checked against what is there, a
/// header that grows past <see cref="MaxHeaderBytes"/> is dropped, and lost sync is found
/// again at the next page. It reads only; what it thinks of the bytes never changes the sound.
/// </summary>
internal sealed class OggTagReader(Action<OggTags> onTags)
{
    /// <summary>The most one header can hold. A cover picture is the only large thing in it.</summary>
    internal const int MaxHeaderBytes = 8 * 1024 * 1024;

    private const int PageHeaderBytes = 27;

    private enum Codec
    {
        None,
        Vorbis,
        Opus,
        Flac,
    }

    // The bytes of the page that is being put together: at most one page (about 65 KB).
    private readonly byte[] _page = new byte[PageHeaderBytes + 255 + (255 * 255)];
    private int _pageLength;

    // The headers of the logical stream that has just started, until its tags are read.
    private Codec _codec;
    private uint _serial;
    private readonly MemoryStream _packet = new();
    private bool _collecting;
    private bool _dropPacket;
    private bool _firstPacket;
    private string? _title;
    private string? _artist;
    private byte[]? _picture;

    public void Feed(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            // Audio between two tracks is most of a stream: with nothing pending, go
            // straight to the next thing that can be a page.
            if (_pageLength == 0)
            {
                var start = data.IndexOf((byte)'O');
                if (start < 0)
                {
                    return;
                }
                data = data[start..];
            }

            var need = BytesOfPage() - _pageLength;
            var take = Math.Min(need, data.Length);
            data[..take].CopyTo(_page.AsSpan(_pageLength));
            _pageLength += take;
            data = data[take..];

            if (!StartsLikeAPage())
            {
                Resync();
                continue;
            }

            if (_pageLength >= PageHeaderBytes && _pageLength == BytesOfPage())
            {
                var length = _pageLength;
                _pageLength = 0;
                ReadPage(_page.AsSpan(0, length));
            }
        }
    }

    /// <summary>How long the page is, as far as its bytes so far tell: the fixed part, then the table of sizes, then all of it.</summary>
    private int BytesOfPage()
    {
        if (_pageLength < PageHeaderBytes)
        {
            return PageHeaderBytes;
        }

        int segments = _page[26];
        if (_pageLength < PageHeaderBytes + segments)
        {
            return PageHeaderBytes + segments;
        }

        var body = 0;
        foreach (var size in _page.AsSpan(PageHeaderBytes, segments))
        {
            body += size;
        }
        return PageHeaderBytes + segments + body;
    }

    private bool StartsLikeAPage()
    {
        var mark = "OggS\0"u8;   // the fifth byte is the version, and there is only version 0
        var known = Math.Min(_pageLength, mark.Length);
        return _page.AsSpan(0, known).SequenceEqual(mark[..known]);
    }

    /// <summary>What was taken for a page is not one: look for a page in the bytes after its first.</summary>
    private void Resync()
    {
        var held = _page.AsSpan(1, _pageLength - 1);
        var next = held.IndexOf((byte)'O');
        if (next < 0)
        {
            _pageLength = 0;
            return;
        }

        var rest = held[next..];
        rest.CopyTo(_page);
        _pageLength = rest.Length;

        if (!StartsLikeAPage())
        {
            Resync();
        }
    }

    private void ReadPage(ReadOnlySpan<byte> page)
    {
        var continued = (page[5] & 1) != 0;
        var starts = (page[5] & 2) != 0;
        var serial = BinaryPrimitives.ReadUInt32LittleEndian(page[14..]);
        int segments = page[26];
        var sizes = page.Slice(PageHeaderBytes, segments);
        var body = page[(PageHeaderBytes + segments)..];

        // Only the pages that hold headers are checked and read; the sound goes by unread.
        if (!starts && (!_collecting || serial != _serial))
        {
            return;
        }

        if (Checksum(page) != BinaryPrimitives.ReadUInt32LittleEndian(page[22..]))
        {
            // Damaged, or not a page at all: nothing in it is used, and a header that ran
            // through it is lost.
            if (!starts)
            {
                _packet.SetLength(0);
                _dropPacket = true;
            }
            return;
        }

        if (starts)
        {
            // A new logical stream. One that is not sound (a video, a skeleton) does not
            // take the place of a sound stream whose headers are being read.
            var first = body[..FirstPacketLength(sizes)];
            var codec = Identify(first);
            if (codec == Codec.None)
            {
                return;
            }

            _codec = codec;
            _serial = serial;
            _collecting = true;
            _firstPacket = true;
            _dropPacket = false;
            _packet.SetLength(0);
            _title = null;
            _artist = null;
            _picture = null;
        }

        // A page that goes on with a packet whose start was not seen, or a page that does
        // not go on with the packet that is open: pages were lost, and that packet with them.
        if (!continued)
        {
            _packet.SetLength(0);
            _dropPacket = false;
        }
        else if (_packet.Length == 0)
        {
            _dropPacket = true;
        }

        var at = 0;
        foreach (var size in sizes)
        {
            if (!_dropPacket)
            {
                if (_packet.Length + size > MaxHeaderBytes)
                {
                    _packet.SetLength(0);
                    _dropPacket = true;
                }
                else
                {
                    _packet.Write(body.Slice(at, size));
                }
            }
            at += size;

            // A size under 255 is the last piece of its packet.
            if (size < 255)
            {
                var whole = !_dropPacket;
                _dropPacket = false;
                if (whole)
                {
                    ReadPacket(_packet.GetBuffer().AsSpan(0, (int)_packet.Length));
                }
                _packet.SetLength(0);

                if (!_collecting)
                {
                    // A cover picture can have been in there: do not hold its memory for hours.
                    _packet.Capacity = 0;
                    return;
                }
            }
        }
    }

    /// <summary>The checksum of a page: CRC-32 with Ogg's polynomial, highest bit first, over the page with its own checksum field as zero.</summary>
    internal static uint Checksum(ReadOnlySpan<byte> page)
    {
        uint crc = 0;
        for (var i = 0; i < page.Length; i++)
        {
            var value = i is >= 22 and < 26 ? (byte)0 : page[i];
            crc = (crc << 8) ^ _crcTable[(crc >> 24) ^ value];
        }
        return crc;
    }

    private static readonly uint[] _crcTable = MakeCrcTable();

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var value = i << 24;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 0x80000000) != 0 ? (value << 1) ^ 0x04C11DB7 : value << 1;
            }
            table[i] = value;
        }
        return table;
    }

    private static int FirstPacketLength(ReadOnlySpan<byte> sizes)
    {
        var length = 0;
        foreach (var size in sizes)
        {
            length += size;
            if (size < 255)
            {
                break;
            }
        }
        return length;
    }

    private static Codec Identify(ReadOnlySpan<byte> packet)
    {
        if (packet.StartsWith("\u0001vorbis"u8))
        {
            return Codec.Vorbis;
        }
        if (packet.StartsWith("OpusHead"u8))
        {
            return Codec.Opus;
        }
        // 0x7F is written as a byte of its own: in a text it would run on into the letters.
        return packet.Length > 5 && packet[0] == 0x7F && packet[1..].StartsWith("FLAC"u8) ? Codec.Flac : Codec.None;
    }

    private void ReadPacket(ReadOnlySpan<byte> packet)
    {
        if (_firstPacket)
        {
            _firstPacket = false;   // it said which codec this is, and nothing else of use here
            return;
        }

        switch (_codec)
        {
            case Codec.Vorbis:
            {
                if (packet.StartsWith("\u0003vorbis"u8))
                {
                    ReadComments(packet[7..]);
                }
                Finish();
            }
            break;

            case Codec.Opus:
            {
                if (packet.StartsWith("OpusTags"u8))
                {
                    ReadComments(packet[8..]);
                }
                Finish();
            }
            break;

            case Codec.Flac:
            {
                // Each packet is one FLAC metadata block until the one marked as the last.
                // A packet that starts with 0xFF is sound: there was no last block.
                if (packet.Length < 4 || packet[0] == 0xFF)
                {
                    Finish();
                    break;
                }

                var type = packet[0] & 0x7F;
                if (type == 4)
                {
                    ReadComments(packet[4..]);
                }
                else if (type == 6)
                {
                    _picture ??= ReadPicture(packet[4..]);
                }

                if ((packet[0] & 0x80) != 0)
                {
                    Finish();
                }
            }
            break;
        }
    }

    private void Finish()
    {
        _collecting = false;
        onTags(new OggTags(_title, _artist, _picture));
        _picture = null;
    }

    /// <summary>The comment list that the three codecs share: a vendor text, a count, then "NAME=value" texts.</summary>
    private void ReadComments(ReadOnlySpan<byte> data)
    {
        if (!TryTake(ref data, out _) || data.Length < 4)
        {
            return;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        data = data[4..];

        for (uint i = 0; i < count; i++)
        {
            if (!TryTake(ref data, out var comment))
            {
                return;
            }

            var equals = comment.IndexOf((byte)'=');
            if (equals <= 0)
            {
                continue;
            }

            var name = comment[..equals];
            var value = comment[(equals + 1)..];
            if (Ascii.EqualsIgnoreCase(name, "TITLE"u8))
            {
                _title ??= Text(value);
            }
            else if (Ascii.EqualsIgnoreCase(name, "ARTIST"u8))
            {
                _artist ??= Text(value);
            }
            else if (_picture is null && Ascii.EqualsIgnoreCase(name, "METADATA_BLOCK_PICTURE"u8))
            {
                _picture = ReadEncodedPicture(value);
            }
        }
    }

    private static string? Text(ReadOnlySpan<byte> value)
    {
        var text = Encoding.UTF8.GetString(value).Trim();
        return text.Length > 0 ? text : null;
    }

    private static byte[]? ReadEncodedPicture(ReadOnlySpan<byte> base64)
    {
        var block = new byte[System.Buffers.Text.Base64.GetMaxDecodedFromUtf8Length(base64.Length)];
        return System.Buffers.Text.Base64.DecodeFromUtf8(base64, block, out _, out var written) == System.Buffers.OperationStatus.Done
            ? ReadPicture(block.AsSpan(0, written))
            : null;
    }

    /// <summary>The picture in a FLAC picture block: its kind, its type, a text, four numbers, then the picture. Numbers are big-endian here.</summary>
    private static byte[]? ReadPicture(ReadOnlySpan<byte> block)
    {
        if (block.Length < 4)
        {
            return null;
        }
        block = block[4..];

        if (!TryTakeBigEndian(ref block, out var type) || !TryTakeBigEndian(ref block, out _) || block.Length < 16)
        {
            return null;
        }
        block = block[16..];

        // The type "-->" means the data is an address of a picture and not a picture. An
        // address out of a radio stream is not fetched.
        if (type.SequenceEqual("-->"u8))
        {
            return null;
        }

        return TryTakeBigEndian(ref block, out var picture) && picture.Length > 0 ? picture.ToArray() : null;
    }

    /// <summary>Takes a piece that has its length in front of it. False when that length is more than there is.</summary>
    private static bool TryTake(ref ReadOnlySpan<byte> data, out ReadOnlySpan<byte> piece)
        => TryTakeLength(ref data, data.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(data) : uint.MaxValue, out piece);

    private static bool TryTakeBigEndian(ref ReadOnlySpan<byte> data, out ReadOnlySpan<byte> piece)
        => TryTakeLength(ref data, data.Length >= 4 ? BinaryPrimitives.ReadUInt32BigEndian(data) : uint.MaxValue, out piece);

    private static bool TryTakeLength(ref ReadOnlySpan<byte> data, uint length, out ReadOnlySpan<byte> piece)
    {
        if (data.Length < 4 || length > (uint)(data.Length - 4))
        {
            piece = default;
            return false;
        }

        piece = data.Slice(4, (int)length);
        data = data[(4 + (int)length)..];
        return true;
    }
}
