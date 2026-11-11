// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.AudioOutput.AirPlay;

namespace OrgZ.Tests;

/// <summary>
/// Apple binary plists - the body format of AirPlay 2's /info and stream SETUP. Round
/// trips prove the encoding; the header/trailer assertions pin the parts a receiver reads
/// first and would reject outright.
/// </summary>
public class BinaryPlistTests
{
    private static object? RoundTrip(object? value) => BinaryPlist.Read(BinaryPlist.Write(value));

    [Fact]
    public void Output_starts_with_the_bplist_magic_and_carries_a_32_byte_trailer()
    {
        var bytes = BinaryPlist.Write(new Dictionary<string, object?> { ["a"] = 1L });

        Assert.Equal("bplist00"u8.ToArray(), bytes[..8]);
        Assert.True(bytes.Length > 40);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(255L)]
    [InlineData(256L)]
    [InlineData(65535L)]
    [InlineData(70000L)]
    [InlineData(7000000000L)]
    [InlineData(-1L)]
    public void Integers_round_trip_across_every_width(long value)
    {
        Assert.Equal(value, RoundTrip(value));
    }

    [Fact]
    public void Booleans_and_strings_round_trip()
    {
        Assert.Equal(true, RoundTrip(true));
        Assert.Equal(false, RoundTrip(false));
        Assert.Equal("timingProtocol", RoundTrip("timingProtocol"));
        Assert.Equal("", RoundTrip(""));
    }

    [Fact]
    public void A_long_string_uses_the_spill_length()
    {
        // Past 14 characters the length moves into a follow-on integer - the branch that
        // silently truncates if the reader and writer disagree.
        var text = new string('x', 300);
        Assert.Equal(text, RoundTrip(text));
    }

    [Fact]
    public void Non_ascii_survives_as_utf16()
    {
        Assert.Equal("Fox’s HomePod", RoundTrip("Fox’s HomePod"));
    }

    [Fact]
    public void Data_round_trips_including_the_32_byte_audio_key_case()
    {
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        Assert.Equal(key, RoundTrip(key));

        var big = Enumerable.Range(0, 500).Select(i => (byte)(i & 0xFF)).ToArray();
        Assert.Equal(big, RoundTrip(big));
    }

    [Fact]
    public void Doubles_round_trip()
    {
        Assert.Equal(44100.0, RoundTrip(44100.0));
    }

    [Fact]
    public void A_setup_shaped_plist_round_trips_whole()
    {
        // The real shape: a stream SETUP body carrying the raw audio key and format ids.
        var shk = Enumerable.Range(0, 32).Select(i => (byte)(i + 1)).ToArray();
        var setup = new Dictionary<string, object?>
        {
            ["timingProtocol"] = "None",
            ["streams"] = new List<object?>
            {
                new Dictionary<string, object?>
                {
                    ["type"] = 96L,             // audio
                    ["audioFormat"] = 262144L,  // 0x40000 = ALAC 44.1/16/2
                    ["ct"] = 2L,                // compression: ALAC
                    ["shk"] = shk,              // the raw 32-byte audio key
                    ["spf"] = 352L,             // samples per frame
                    ["isMedia"] = true,
                },
            },
        };

        var result = Assert.IsType<Dictionary<string, object?>>(RoundTrip(setup));
        Assert.Equal("None", result["timingProtocol"]);

        var streams = Assert.IsType<List<object?>>(result["streams"]);
        var stream = Assert.IsType<Dictionary<string, object?>>(streams[0]);
        Assert.Equal(96L, stream["type"]);
        Assert.Equal(262144L, stream["audioFormat"]);
        Assert.Equal(2L, stream["ct"]);
        Assert.Equal(352L, stream["spf"]);
        Assert.Equal(true, stream["isMedia"]);
        Assert.Equal(shk, stream["shk"]);
    }

    [Fact]
    public void A_reply_shaped_plist_round_trips()
    {
        // What SETUP answers with - the ports we then stream to.
        var reply = new Dictionary<string, object?>
        {
            ["eventPort"] = 7011L,
            ["timingPort"] = 0L,
            ["streams"] = new List<object?>
            {
                new Dictionary<string, object?> { ["dataPort"] = 51000L, ["controlPort"] = 51001L, ["type"] = 96L },
            },
        };

        var result = Assert.IsType<Dictionary<string, object?>>(RoundTrip(reply));
        var stream = Assert.IsType<Dictionary<string, object?>>(Assert.IsType<List<object?>>(result["streams"])[0]);

        Assert.Equal(7011L, result["eventPort"]);
        Assert.Equal(51000L, stream["dataPort"]);
        Assert.Equal(51001L, stream["controlPort"]);
    }

    [Fact]
    public void A_dictionary_past_fourteen_entries_uses_the_spill_length()
    {
        var big = new Dictionary<string, object?>();
        for (var i = 0; i < 40; i++)
        {
            big[$"key{i}"] = (long)i;
        }

        var result = Assert.IsType<Dictionary<string, object?>>(RoundTrip(big));

        Assert.Equal(40, result.Count);
        Assert.Equal(39L, result["key39"]);
    }

    [Fact]
    public void Garbage_is_rejected_rather_than_half_parsed()
    {
        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(new byte[8]));
        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read("not a plist at all......."u8.ToArray()));
    }

    [Fact]
    public void An_unsupported_type_throws_instead_of_emitting_a_misread_plist()
    {
        Assert.Throws<NotSupportedException>(() => BinaryPlist.Write(new object()));
    }

    // ── A plist from a speaker that lies ──────────────────────
    //
    // The reply to SETUP and /info comes from whatever answers on the network. Each case below
    // is a plist whose own fields ask for more memory or more work than its bytes could hold.

    /// <summary>A bplist built from raw object bytes: magic, objects, a 1-byte offset table, trailer.</summary>
    private static byte[] Plist(int root, params byte[][] objects)
    {
        var bytes = new List<byte>("bplist00"u8.ToArray());
        var offsets = new List<byte>();

        foreach (var value in objects)
        {
            offsets.Add((byte)bytes.Count);
            bytes.AddRange(value);
        }

        var tableStart = bytes.Count;
        bytes.AddRange(offsets);
        bytes.AddRange(Trailer(offsetSize: 1, refSize: 1, count: (ulong)objects.Length, root: (ulong)root, tableStart: (ulong)tableStart));
        return [.. bytes];
    }

    private static byte[] Trailer(byte offsetSize, byte refSize, ulong count, ulong root, ulong tableStart)
    {
        var trailer = new byte[32];
        trailer[6] = offsetSize;
        trailer[7] = refSize;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(8), count);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(16), root);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(24), tableStart);
        return trailer;
    }

    /// <summary>A valid plist with its trailer replaced.</summary>
    private static byte[] WithTrailer(byte[] plist, Func<(byte OffsetSize, byte RefSize, ulong Count, ulong Root, ulong TableStart), (byte, byte, ulong, ulong, ulong)> change)
    {
        var copy = (byte[])plist.Clone();
        var t = copy.AsSpan(copy.Length - 32);
        var now = (t[6], t[7],
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(t[8..]),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(t[16..]),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(t[24..]));
        var (offsetSize, refSize, count, root, tableStart) = change(now);
        Trailer(offsetSize, refSize, count, root, tableStart).CopyTo(t);
        return copy;
    }

    private static readonly byte[] Valid = BinaryPlist.Write(new Dictionary<string, object?> { ["streams"] = new List<object?> { 1L, "two", new byte[] { 3 } } });

    [Theory]
    [InlineData(0x7FFF_FFFFUL)]
    [InlineData(0x8000_0000UL)]
    [InlineData(0xFFFF_FFFF_FFFF_FFFFUL)]
    [InlineData(1_000_000UL)]
    public void An_object_count_the_data_could_not_hold_is_refused(ulong count)
    {
        var lying = WithTrailer(Valid, t => (t.OffsetSize, t.RefSize, count, t.Root, t.TableStart));

        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(lying));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(9, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 9)]
    [InlineData(255, 255)]
    public void A_field_width_the_format_does_not_have_is_refused(byte offsetSize, byte refSize)
    {
        var lying = WithTrailer(Valid, t => (offsetSize, refSize, t.Count, t.Root, t.TableStart));

        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(lying));
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(7UL)]
    [InlineData(100_000UL)]
    [InlineData(0xFFFF_FFFF_FFFF_FFFFUL)]
    public void An_offset_table_that_is_not_inside_the_data_is_refused(ulong tableStart)
    {
        var lying = WithTrailer(Valid, t => (t.OffsetSize, t.RefSize, t.Count, t.Root, tableStart));

        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(lying));
    }

    [Fact]
    public void A_root_that_is_not_an_object_reads_as_nothing()
    {
        var lying = WithTrailer(Valid, t => (t.OffsetSize, t.RefSize, t.Count, 9999, t.TableStart));

        Assert.Null(BinaryPlist.Read(lying));
    }

    [Fact]
    public void An_array_that_claims_two_billion_items_is_refused()
    {
        // 0xAF = array with a spill length; 0x12 = a 4-byte integer; then 0x7FFFFFFF.
        var plist = Plist(0, [0xAF, 0x12, 0x7F, 0xFF, 0xFF, 0xFF]);

        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(plist));
    }

    [Fact]
    public void A_dictionary_that_claims_more_entries_than_the_data_holds_is_refused()
    {
        var plist = Plist(0, [0xDF, 0x11, 0xFF, 0xFF]);

        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(plist));
    }

    [Theory]
    [InlineData(0x4F)]   // data
    [InlineData(0x5F)]   // ASCII string
    [InlineData(0x6F)]   // UTF-16 string
    public void Bytes_or_text_longer_than_the_data_are_refused(byte marker)
    {
        var plist = Plist(0, [marker, 0x12, 0x00, 0x10, 0x00, 0x00, (byte)'x']);

        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(plist));
    }

    [Fact]
    public void A_length_that_is_not_an_integer_is_refused()
    {
        // 0xAF says "the length follows as an integer"; 0x55 is a string marker, not one.
        var plist = Plist(0, [0xAF, 0x55, 0x01]);

        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(plist));
    }

    [Fact]
    public void An_integer_wider_than_the_format_allows_is_refused()
    {
        var plist = Plist(0, [0x1F, 0x00]);

        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(plist));
    }

    [Fact]
    public void An_object_placed_in_the_trailer_is_refused()
    {
        var lying = (byte[])Valid.Clone();
        var tableStart = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(lying.AsSpan(lying.Length - 8));
        lying[tableStart] = (byte)(lying.Length - 4);   // first object: inside the trailer

        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(lying));
    }

    [Fact]
    public void An_array_that_contains_itself_is_refused()
    {
        // Object 0 is an array of one item, and the item is object 0.
        var plist = Plist(0, [0xA1, 0x00]);

        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(plist));
    }

    [Fact]
    public void Two_objects_that_contain_each_other_are_refused()
    {
        var plist = Plist(0, [0xA1, 0x01], [0xA1, 0x00]);

        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(plist));
    }

    [Fact]
    public void A_child_named_many_times_is_read_once()
    {
        // 48 arrays, each holding the next one twice, ending in the integer 7. Read naively
        // that is two to the power of 48 parses - the test would never finish.
        const int levels = 48;
        var objects = new byte[levels + 1][];
        for (var i = 0; i < levels; i++)
        {
            objects[i] = [0xA2, (byte)(i + 1), (byte)(i + 1)];
        }
        objects[levels] = [0x10, 0x07];

        var root = Assert.IsType<List<object?>>(BinaryPlist.Read(Plist(0, objects)));

        Assert.Equal(2, root.Count);
        Assert.Same(root[0], root[1]);

        object? node = root;
        for (var i = 0; i < levels; i++)
        {
            node = Assert.IsType<List<object?>>(node)[0];
        }
        Assert.Equal(7L, node);
    }

    [Fact]
    public void A_child_id_beyond_the_table_reads_as_nothing()
    {
        var plist = Plist(0, [0xA1, 0x63]);

        var root = Assert.IsType<List<object?>>(BinaryPlist.Read(plist));

        Assert.Null(Assert.Single(root));
    }

    [Fact]
    public void A_plist_cut_short_is_refused()
    {
        // The whole body removed, the trailer kept: every offset now points at nothing.
        var body = Valid.AsSpan(0, 8).ToArray();
        var cut = body.Concat(Valid.AsSpan(Valid.Length - 32).ToArray()).ToArray();

        Assert.Throws<InvalidDataException>(() => BinaryPlist.Read(cut));
    }

    [Fact]
    public void No_damage_to_a_plist_makes_the_reader_fail_any_other_way()
    {
        // A fixed seed, so a failure names a case that fails again. Every damaged copy must
        // either read or be refused as bad data: never another exception, never a long run.
        var random = new Random(20261110);
        var source = BinaryPlist.Write(new Dictionary<string, object?>
        {
            ["streams"] = new List<object?> { new Dictionary<string, object?> { ["type"] = 96L, ["dataPort"] = 7000L, ["shk"] = new byte[32] } },
            ["timingPeerInfo"] = new Dictionary<string, object?> { ["Addresses"] = new List<object?> { "192.168.1.20", "fe80::1" }, ["ID"] = "ünïcode" },
            ["eventPort"] = 7001L,
            ["ok"] = true,
        });

        var watch = System.Diagnostics.Stopwatch.StartNew();

        for (var round = 0; round < 20_000; round++)
        {
            var damaged = (byte[])source.Clone();
            var flips = 1 + random.Next(4);
            for (var f = 0; f < flips; f++)
            {
                // Past the magic: damage there is the "not a plist" case, covered above.
                damaged[8 + random.Next(damaged.Length - 8)] = (byte)random.Next(256);
            }

            try
            {
                BinaryPlist.Read(damaged);
            }
            catch (InvalidDataException)
            {
            }
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"20,000 damaged plists took {watch.Elapsed}");
    }
}
