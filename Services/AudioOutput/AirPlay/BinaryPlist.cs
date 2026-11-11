// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using System.Text;

namespace OrgZ.Services.AudioOutput.AirPlay;

/// <summary>
/// Apple binary property lists (<c>bplist00</c>) - the body format of AirPlay 2's
/// <c>/info</c> and stream <c>SETUP</c>. .NET has no built-in, and AirPlay 2 abandoned the
/// header-based transport RAOP used, so a sender can't negotiate ports without this.
///
/// Scoped to the types AirPlay actually exchanges: dictionaries, arrays, strings, data,
/// integers, booleans and reals. Anything else throws rather than emitting a plist the
/// receiver will silently misread.
/// </summary>
internal static class BinaryPlist
{
    private static readonly byte[] Magic = "bplist00"u8.ToArray();

    // ── Writing ──────────────────────────────────────────────

    /// <summary>Apple's reference date - CFDate counts seconds from here, not from 1970.</summary>
    internal static readonly DateTime AppleEpoch = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static byte[] Write(object? root)
    {
        // Flatten first: the format addresses objects by index, so every node needs an id
        // before any of them can be encoded.
        var objects = new List<object?>();
        Flatten(root, objects);

        var refSize = ByteWidth(objects.Count);
        var body = new MemoryStream();
        body.Write(Magic);

        var offsets = new long[objects.Count];
        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i] = body.Position;
            WriteObject(body, objects[i], objects, refSize);
        }

        var offsetTableStart = body.Position;
        var offsetSize = ByteWidth(offsetTableStart);
        foreach (var offset in offsets)
        {
            WriteSized(body, (ulong)offset, offsetSize);
        }

        // Trailer: 5 unused + sort version + offset width + ref width + counts.
        var trailer = new byte[32];
        trailer[6] = (byte)offsetSize;
        trailer[7] = (byte)refSize;
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(8), (ulong)objects.Count);
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(16), 0);   // root is object 0
        BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(24), (ulong)offsetTableStart);
        body.Write(trailer);

        return body.ToArray();
    }

    /// <summary>Depth-first walk assigning object ids; the root always lands at index 0.</summary>
    private static void Flatten(object? value, List<object?> objects)
    {
        objects.Add(value);

        switch (value)
        {
            case IDictionary<string, object?> dict:
            {
                foreach (var key in dict.Keys)
                {
                    Flatten(key, objects);
                }
                foreach (var item in dict.Values)
                {
                    Flatten(item, objects);
                }
            }
            break;

            case IReadOnlyList<object?> list:
            {
                foreach (var item in list)
                {
                    Flatten(item, objects);
                }
            }
            break;
        }
    }

    private static void WriteObject(Stream output, object? value, List<object?> objects, int refSize)
    {
        switch (value)
        {
            case null:
            {
                output.WriteByte(0x00);
            }
            break;

            case bool b:
            {
                output.WriteByte(b ? (byte)0x09 : (byte)0x08);
            }
            break;

            case byte[] data:
            {
                WriteMarkerAndLength(output, 0x40, data.Length);
                output.Write(data);
            }
            break;

            case string text:
            {
                if (text.All(char.IsAscii))
                {
                    WriteMarkerAndLength(output, 0x50, text.Length);
                    output.Write(Encoding.ASCII.GetBytes(text));
                }
                else
                {
                    // Non-ASCII goes out as UTF-16BE, with the length in CHARACTERS.
                    var utf16 = Encoding.BigEndianUnicode.GetBytes(text);
                    WriteMarkerAndLength(output, 0x60, utf16.Length / 2);
                    output.Write(utf16);
                }
            }
            break;

            case double real:
            {
                output.WriteByte(0x23);
                var bytes = new byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(bytes, real);
                output.Write(bytes);
            }
            break;

            case DateTime date:
            {
                // CFDate: marker 0x33, then a big-endian double of SECONDS SINCE
                // 2001-01-01 UTC - Apple's epoch, not Unix's. MediaRemote's now-playing
                // Timestamp is one of these, and the receiver extrapolates the playback
                // position from it, so an epoch 31 years out is not a cosmetic error.
                output.WriteByte(0x33);

                var seconds = (date.ToUniversalTime() - AppleEpoch).TotalSeconds;
                var stamp = new byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(stamp, seconds);
                output.Write(stamp);
            }
            break;

            case sbyte or short or int or long or byte or ushort or uint or ulong:
            {
                WriteInteger(output, Convert.ToInt64(value));
            }
            break;

            case IDictionary<string, object?> dict:
            {
                WriteMarkerAndLength(output, 0xD0, dict.Count);
                foreach (var key in dict.Keys)
                {
                    WriteSized(output, (ulong)IndexOfSame(objects, key), refSize);
                }
                foreach (var item in dict.Values)
                {
                    WriteSized(output, (ulong)IndexOfSame(objects, item), refSize);
                }
            }
            break;

            case IReadOnlyList<object?> list:
            {
                WriteMarkerAndLength(output, 0xA0, list.Count);
                foreach (var item in list)
                {
                    WriteSized(output, (ulong)IndexOfSame(objects, item), refSize);
                }
            }
            break;

            default:
            {
                throw new NotSupportedException($"BinaryPlist can't write {value.GetType().Name}.");
            }
        }
    }

    private static void WriteInteger(Stream output, long value)
    {
        // Widths are powers of two; negatives always take the full 8 bytes so the sign survives.
        if (value is >= 0 and <= byte.MaxValue)
        {
            output.WriteByte(0x10);
            output.WriteByte((byte)value);
        }
        else if (value is >= 0 and <= ushort.MaxValue)
        {
            output.WriteByte(0x11);
            var b = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)value);
            output.Write(b);
        }
        else if (value is >= 0 and <= uint.MaxValue)
        {
            output.WriteByte(0x12);
            var b = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, (uint)value);
            output.Write(b);
        }
        else
        {
            output.WriteByte(0x13);
            var b = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(b, value);
            output.Write(b);
        }
    }

    /// <summary>Marker nibble + length, spilling to a follow-on integer past 14.</summary>
    private static void WriteMarkerAndLength(Stream output, byte marker, int length)
    {
        if (length < 15)
        {
            output.WriteByte((byte)(marker | length));
            return;
        }

        output.WriteByte((byte)(marker | 0x0F));
        WriteInteger(output, length);
    }

    private static void WriteSized(Stream output, ulong value, int size)
    {
        for (var shift = (size - 1) * 8; shift >= 0; shift -= 8)
        {
            output.WriteByte((byte)((value >> shift) & 0xFF));
        }
    }

    /// <summary>
    /// Reference equality for containers, value equality for scalars - two equal strings
    /// were flattened as separate objects, so index lookup must match the same way.
    /// </summary>
    private static int IndexOfSame(List<object?> objects, object? value)
    {
        for (var i = 0; i < objects.Count; i++)
        {
            if (ReferenceEquals(objects[i], value) || (objects[i] is not null && objects[i]!.Equals(value)))
            {
                return i;
            }
        }
        return 0;
    }

    private static int ByteWidth(long count) => count switch
    {
        <= byte.MaxValue => 1,
        <= ushort.MaxValue => 2,
        <= uint.MaxValue => 4,
        _ => 8,
    };

    // ── Reading ──────────────────────────────────────────────

    /// <summary>
    /// Parses a bplist. Used on SETUP replies, which carry the receiver's ports.
    ///
    /// The bytes come from a speaker on the network, so every count, offset and length in them
    /// is checked against the size of the data before it is used: none of them may ask for
    /// more memory, or more work, than the data itself could hold. Anything that does not fit
    /// throws <see cref="InvalidDataException"/>.
    /// </summary>
    public static object? Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < 40 || !data[..8].SequenceEqual(Magic))
        {
            throw new InvalidDataException("Not a binary plist.");
        }

        try
        {
            var trailer = data[^32..];
            int offsetSize = trailer[6];
            int refSize = trailer[7];
            var count = BinaryPrimitives.ReadUInt64BigEndian(trailer[8..]);
            var rootIndex = BinaryPrimitives.ReadUInt64BigEndian(trailer[16..]);
            var tableStart = BinaryPrimitives.ReadUInt64BigEndian(trailer[24..]);

            // Where objects and the offset table live: after the 8-byte magic, before the trailer.
            var bodyEnd = (ulong)(data.Length - 32);

            if (offsetSize is < 1 or > 8 || refSize is < 1 or > 8)
            {
                throw new InvalidDataException("bplist trailer names an impossible field width.");
            }

            // The table has one entry per object. A count the table could not hold is a lie,
            // and it is the number the arrays below are sized by.
            if (tableStart < 8 || tableStart > bodyEnd || count > (bodyEnd - tableStart) / (ulong)offsetSize)
            {
                throw new InvalidDataException("bplist trailer names more objects than the data holds.");
            }

            var offsets = new int[(int)count];
            for (var i = 0; i < offsets.Length; i++)
            {
                var offset = ReadSized(data[((int)tableStart + (i * offsetSize))..], offsetSize);
                if (offset < 8 || offset >= bodyEnd)
                {
                    throw new InvalidDataException("bplist object lies outside the data.");
                }

                offsets[i] = (int)offset;
            }

            if (rootIndex >= count)
            {
                return null;
            }

            var reader = new Reader(offsets, refSize, (int)bodyEnd);
            return reader.ReadObject(data, (int)rootIndex, 0);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            // A read past the end of the data: the plist is cut short or its fields disagree.
            throw new InvalidDataException("bplist is truncated or malformed.", ex);
        }
    }

    /// <summary>
    /// Containers address their children by object id, so nothing in the format stops a
    /// receiver from sending a dict whose value points back at itself. That recurses until
    /// the stack dies, and a StackOverflowException can't be caught - the depth cap is the
    /// only thing between a hostile (or merely broken) peer and the process.
    /// </summary>
    private const int MaxDepth = 64;

    /// <summary>
    /// One parse. Each object is read once and kept: a container that names the same child
    /// many times gets the one parsed child back. Without that, a small plist whose every
    /// level names the level below twice is parsed two to the power of its depth times.
    /// </summary>
    private sealed class Reader(int[] offsets, int refSize, int bodyEnd)
    {
        private const byte NotRead = 0;
        private const byte Reading = 1;
        private const byte Done = 2;

        private readonly object?[] _values = new object?[offsets.Length];
        private readonly byte[] _state = new byte[offsets.Length];

        internal object? ReadObject(ReadOnlySpan<byte> data, int index, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new InvalidDataException("bplist nesting too deep.");
            }

            if (index < 0 || index >= offsets.Length)
            {
                return null;
            }

            if (_state[index] == Done)
            {
                return _values[index];
            }

            if (_state[index] == Reading)
            {
                throw new InvalidDataException("bplist object contains itself.");
            }

            _state[index] = Reading;
            var value = Parse(data, index, depth);
            _values[index] = value;
            _state[index] = Done;
            return value;
        }

        private object? Parse(ReadOnlySpan<byte> data, int index, int depth)
        {
            var pos = offsets[index];
            var marker = data[pos];
            var type = marker & 0xF0;
            var length = marker & 0x0F;

            switch (type)
            {
                case 0x00:
                {
                    return marker switch { 0x08 => false, 0x09 => true, _ => null };
                }

                case 0x10:
                {
                    // 1, 2, 4, 8 or 16 bytes. Anything wider is not an integer the format has.
                    if (length > 4)
                    {
                        throw new InvalidDataException($"Unsupported bplist integer width {1 << length}.");
                    }

                    var width = 1 << length;
                    return (long)ReadSized(data[(pos + 1)..], width);
                }

                case 0x20:
                {
                    // The nibble is the width exponent: 0x22 is a 4-byte float, 0x23 an 8-byte
                    // double. Reading eight bytes either way decodes a float32 as garbage that
                    // spills into the next object.
                    if (length == 2)
                    {
                        return (double)BinaryPrimitives.ReadSingleBigEndian(data[(pos + 1)..]);
                    }

                    if (length == 3)
                    {
                        return BinaryPrimitives.ReadDoubleBigEndian(data[(pos + 1)..]);
                    }

                    throw new InvalidDataException($"Unsupported bplist real width {1 << length}.");
                }

                case 0x30:
                {
                    // CFDate - the same big-endian double as a real, counted from Apple's epoch
                    // rather than Unix's. The writer has emitted these since the now-playing push
                    // needed one; a reader that couldn't take them back made the format
                    // asymmetric, which is only ever discovered by something that reads its own
                    // output.
                    return AppleEpoch.AddSeconds(BinaryPrimitives.ReadDoubleBigEndian(data[(pos + 1)..]));
                }

                case 0x40:
                {
                    var (len, start) = ReadLength(data, pos, length, bytesPerItem: 1);
                    return data.Slice(start, len).ToArray();
                }

                case 0x50:
                {
                    var (len, start) = ReadLength(data, pos, length, bytesPerItem: 1);
                    return Encoding.ASCII.GetString(data.Slice(start, len));
                }

                case 0x60:
                {
                    var (len, start) = ReadLength(data, pos, length, bytesPerItem: 2);
                    return Encoding.BigEndianUnicode.GetString(data.Slice(start, len * 2));
                }

                case 0xA0:
                {
                    var (len, start) = ReadLength(data, pos, length, bytesPerItem: refSize);
                    var array = new List<object?>(len);
                    for (var i = 0; i < len; i++)
                    {
                        array.Add(ReadObject(data, ChildIndex(data, start + (i * refSize)), depth + 1));
                    }
                    return array;
                }

                case 0xD0:
                {
                    var (len, start) = ReadLength(data, pos, length, bytesPerItem: 2 * refSize);
                    var dict = new Dictionary<string, object?>();
                    for (var i = 0; i < len; i++)
                    {
                        var keyIndex = ChildIndex(data, start + (i * refSize));
                        var valueIndex = ChildIndex(data, start + ((len + i) * refSize));
                        if (ReadObject(data, keyIndex, depth + 1) is string key)
                        {
                            dict[key] = ReadObject(data, valueIndex, depth + 1);
                        }
                    }
                    return dict;
                }
            }

            return null;
        }

        /// <summary>An object id a container names. One beyond the table reads as "no object", as before.</summary>
        private int ChildIndex(ReadOnlySpan<byte> data, int at)
        {
            var id = ReadSized(data[at..], refSize);
            return id < (ulong)offsets.Length ? (int)id : -1;
        }

        /// <summary>
        /// Resolves a marker's length, following the spill integer when the nibble is 0xF. The
        /// length counts items of <paramref name="bytesPerItem"/> bytes each; one that needs
        /// more bytes than are left in the data is refused before anything is sized by it.
        /// </summary>
        private (int Length, int Start) ReadLength(ReadOnlySpan<byte> data, int pos, int nibble, int bytesPerItem)
        {
            ulong length;
            int start;

            if (nibble != 0x0F)
            {
                length = (ulong)nibble;
                start = pos + 1;
            }
            else
            {
                var intMarker = data[pos + 1];
                if ((intMarker & 0xF0) != 0x10 || (intMarker & 0x0F) > 3)
                {
                    throw new InvalidDataException("bplist length is not an integer.");
                }

                var width = 1 << (intMarker & 0x0F);
                length = ReadSized(data[(pos + 2)..], width);
                start = pos + 2 + width;
            }

            if (start > bodyEnd || length > (ulong)(bodyEnd - start) / (ulong)bytesPerItem)
            {
                throw new InvalidDataException("bplist object is longer than the data.");
            }

            return ((int)length, start);
        }
    }

    private static ulong ReadSized(ReadOnlySpan<byte> data, int size)
    {
        ulong value = 0;
        for (var i = 0; i < size; i++)
        {
            value = (value << 8) | data[i];
        }
        return value;
    }
}
