// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using System.Text;

namespace OrgZ.Tests;

/// <summary>
/// Reading titles and pictures out of an Ogg radio stream. The streams here are built page
/// by page, so a test can cut, damage and join them; one test reads files that the real
/// ffmpeg program wrote, which also proves the checksum.
/// </summary>
public sealed class OggTagReaderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "OrgZ-OggTags-" + Guid.NewGuid().ToString("N"));

    public OggTagReaderTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose() => TestTemp.Delete(_folder);

    // ── Building a stream ─────────────────────────────────────

    /// <summary>The pages of one logical stream that hold these packets. A page is closed after each packet, or when it is full.</summary>
    private static byte[] Pages(uint serial, params byte[][] packets)
    {
        using var all = new MemoryStream();
        uint sequence = 0;

        for (var p = 0; p < packets.Length; p++)
        {
            var packet = packets[p];
            var sizes = new List<byte>();
            for (var left = packet.Length; ; left -= 255)
            {
                sizes.Add((byte)Math.Min(left, 255));
                if (left < 255)
                {
                    break;
                }
            }

            var at = 0;
            for (var s = 0; s < sizes.Count; s += 255)
            {
                var table = sizes.Skip(s).Take(255).ToArray();
                var body = table.Sum(size => size);
                var page = new byte[27 + table.Length + body];
                "OggS"u8.CopyTo(page);
                page[5] = (byte)((s > 0 ? 1 : 0) | (p == 0 && s == 0 ? 2 : 0));
                BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14), serial);
                BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(18), sequence++);
                page[26] = (byte)table.Length;
                table.CopyTo(page, 27);
                packet.AsSpan(at, body).CopyTo(page.AsSpan(27 + table.Length));
                at += body;
                BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), OggTagReader.Checksum(page));
                all.Write(page);
            }
        }

        return all.ToArray();
    }

    private static byte[] Comments(params string[] comments)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(4);
        writer.Write("test"u8);
        writer.Write(comments.Length);
        foreach (var comment in comments)
        {
            var bytes = Encoding.UTF8.GetBytes(comment);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] PictureBlock(byte[] picture, string type = "image/png")
    {
        using var stream = new MemoryStream();
        void Number(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            stream.Write(bytes);
        }

        Number(3);
        Number(type.Length);
        stream.Write(Encoding.ASCII.GetBytes(type));
        Number(5);
        stream.Write("Cover"u8);
        Number(1);
        Number(1);
        Number(24);
        Number(0);
        Number(picture.Length);
        stream.Write(picture);
        return stream.ToArray();
    }

    private static string PictureComment(byte[] picture, string type = "image/png") => "METADATA_BLOCK_PICTURE=" + Convert.ToBase64String(PictureBlock(picture, type));

    private static readonly byte[] Sound = [.. Enumerable.Range(0, 3000).Select(i => (byte)(i * 7))];

    private static byte[] Vorbis(uint serial, params string[] comments)
        => Pages(serial, [1, .. "vorbis"u8, .. new byte[23]], [3, .. "vorbis"u8, .. Comments(comments), 1], [5, .. "vorbis"u8, .. new byte[400]], Sound, Sound);

    private static byte[] Opus(uint serial, params string[] comments)
        => Pages(serial, [.. "OpusHead"u8, .. new byte[11]], [.. "OpusTags"u8, .. Comments(comments)], Sound, Sound);

    private static byte[] Flac(uint serial, byte[]? picture, params string[] comments)
    {
        var list = Comments(comments);
        byte[] commentBlock = [(byte)(picture is null ? 0x84 : 0x04), (byte)(list.Length >> 16), (byte)(list.Length >> 8), (byte)list.Length, .. list];
        byte[] first = [0x7F, .. "FLAC"u8, 1, 0, 0, 1, .. "fLaC"u8, 0, 0, 0, 34, .. new byte[34]];
        byte[] sound = [0xFF, 0xF8, .. Sound];
        if (picture is null)
        {
            return Pages(serial, first, commentBlock, sound, sound);
        }

        var block = PictureBlock(picture);
        return Pages(serial, first, commentBlock, [0x86, (byte)(block.Length >> 16), (byte)(block.Length >> 8), (byte)block.Length, .. block], sound, sound);
    }

    private static List<OggTags> Read(byte[] stream, int piece = 4096)
    {
        var found = new List<OggTags>();
        var reader = new OggTagReader(found.Add);
        for (var at = 0; at < stream.Length; at += piece)
        {
            reader.Feed(stream.AsSpan(at, Math.Min(piece, stream.Length - at)));
        }
        return found;
    }

    // ── What a stream says ────────────────────────────────────

    public static TheoryData<string> Codecs => ["vorbis", "opus", "flac"];

    private static byte[] Track(string codec, uint serial, params string[] comments) => codec switch
    {
        "vorbis" => Vorbis(serial, comments),
        "opus" => Opus(serial, comments),
        _ => Flac(serial, null, comments),
    };

    [Theory]
    [MemberData(nameof(Codecs))]
    public void Each_track_of_a_station_is_told_once_with_its_title_and_artist(string codec)
    {
        byte[] stream = [.. Track(codec, 1, "TITLE=Night Drive", "ARTIST=The Band"), .. Track(codec, 2, "title=Glass Härbor", "Artist=Övrigt")];

        var found = Read(stream);

        Assert.Equal(["The Band - Night Drive", "Övrigt - Glass Härbor"], found.Select(tags => tags.DisplayTitle));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(26)]
    [InlineData(1000)]
    public void The_size_of_the_pieces_does_not_matter(int piece)
    {
        var picture = Enumerable.Range(0, 150_000).Select(i => (byte)(i * 31)).ToArray();
        byte[] stream = [.. Vorbis(1, "TITLE=One", PictureComment(picture)), .. Opus(2, "TITLE=Two"), .. Flac(3, picture, "TITLE=Three")];

        var found = Read(stream, piece);

        Assert.Equal(["One", "Two", "Three"], found.Select(tags => tags.DisplayTitle));
        Assert.Equal(picture, found[0].Picture);   // longer than two pages
        Assert.Null(found[1].Picture);
        Assert.Equal(picture, found[2].Picture);   // in a block of its own, as FLAC has it
    }

    [Theory]
    [InlineData(new[] { "TITLE=Night Drive" }, "Night Drive")]
    [InlineData(new[] { "ARTIST=The Band" }, null)]
    [InlineData(new[] { "TITLE=  ", "ARTIST=The Band" }, null)]
    [InlineData(new string[0], null)]
    [InlineData(new[] { "no equals sign", "=no name", "TITLE=Night = Drive" }, "Night = Drive")]
    [InlineData(new[] { "TITLE=First", "TITLE=Second" }, "First")]
    public void A_track_is_named_by_what_its_tags_hold(string[] comments, string? expected)
    {
        Assert.Equal(expected, Assert.Single(Read(Vorbis(1, comments))).DisplayTitle);
    }

    [Fact]
    public void A_picture_that_is_only_an_address_is_not_taken()
    {
        var tags = Assert.Single(Read(Vorbis(1, "TITLE=One", PictureComment("http://example.invalid/a.png"u8.ToArray(), "-->"))));

        Assert.Equal("One", tags.DisplayTitle);
        Assert.Null(tags.Picture);
    }

    // ── Bytes that cannot be trusted ──────────────────────────

    [Fact]
    public void A_listener_who_tunes_in_in_the_middle_gets_the_next_track()
    {
        var first = Vorbis(1, "TITLE=One");
        byte[] stream = [.. first[^4000..], .. Vorbis(2, "TITLE=Two")];

        Assert.Equal(["Two"], Read(stream, piece: 100).Select(tags => tags.DisplayTitle));
    }

    /// <summary>What comes right before a page can look like the start of one: the page itself must still be found.</summary>
    [Theory]
    [InlineData("O", 1)]
    [InlineData("O", 4096)]
    [InlineData("OggO", 4096)]
    [InlineData("OO gg OggOgg", 5)]
    [InlineData("OggS", 4096)]
    public void A_page_right_after_bytes_that_look_like_its_start_is_found(string before, int piece)
    {
        byte[] stream = [.. Encoding.ASCII.GetBytes(before), .. Vorbis(1, "TITLE=One")];

        Assert.Equal(["One"], Read(stream, piece).Select(tags => tags.DisplayTitle));
    }

    [Fact]
    public void A_header_with_a_damaged_page_names_no_track_and_the_next_track_is_read()
    {
        var damaged = Vorbis(1, "TITLE=One");
        var at = damaged.AsSpan().IndexOf("TITLE=One"u8);
        damaged[at + 6] = (byte)'X';   // the checksum no longer fits
        byte[] stream = [.. damaged, .. Vorbis(2, "TITLE=Two")];

        Assert.Equal([null, "Two"], Read(stream).Select(tags => tags.DisplayTitle));
    }

    [Fact]
    public void Another_stream_beside_the_sound_does_not_disturb_it()
    {
        // Two streams at once: their pages take turns, the first page of each at the front.
        var sound = Vorbis(1, "TITLE=One");
        var other = Pages(9, [0x80, .. "theora"u8, .. new byte[30]], [0x81, .. "theora"u8, .. Comments("TITLE=A Film")]);
        var firstSoundPage = 27 + 1 + 30;
        var firstOtherPage = 27 + 1 + 37;
        byte[] stream = [.. sound[..firstSoundPage], .. other[..firstOtherPage], .. other[firstOtherPage..], .. sound[firstSoundPage..]];

        Assert.Equal(["One"], Read(stream).Select(tags => tags.DisplayTitle));
    }

    [Fact]
    public void A_header_that_is_larger_than_any_cover_is_dropped_and_the_next_track_is_read()
    {
        byte[] huge = [3, .. "vorbis"u8, .. Comments("TITLE=One", "JUNK=" + new string('x', OggTagReader.MaxHeaderBytes))];
        byte[] stream = [.. Pages(1, [1, .. "vorbis"u8, .. new byte[23]], huge, [5, .. "vorbis"u8, .. new byte[40]], Sound), .. Vorbis(2, "TITLE=Two")];

        Assert.Equal([null, "Two"], Read(stream, piece: 65536).Select(tags => tags.DisplayTitle));
    }

    [Theory]
    [InlineData(0xFFFFFFFFu)]
    [InlineData(0x7FFFFFFFu)]
    [InlineData(1000u)]
    public void A_length_that_is_more_than_there_is_ends_the_list_and_nothing_else(uint length)
    {
        var list = Comments("TITLE=One", "ARTIST=The Band");
        BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(4 + 4 + 4 + 4 + 9), length);   // the length of the second comment
        var stream = Pages(1, [1, .. "vorbis"u8, .. new byte[23]], [3, .. "vorbis"u8, .. list], [5, .. "vorbis"u8], Sound);

        Assert.Equal(["One"], Read(stream).Select(tags => tags.DisplayTitle));
    }

    [Fact]
    public void Damage_anywhere_never_throws_and_never_gives_a_name_that_was_not_sent()
    {
        byte[] good = [.. Vorbis(1, "TITLE=One", "ARTIST=The Band", PictureComment(Sound)), .. Opus(2, "TITLE=Two"), .. Flac(3, Sound, "TITLE=Three")];
        string?[] sent = ["The Band - One", "Two", "Three", null];
        var random = new Random(20261130);

        for (var run = 0; run < 3000; run++)
        {
            var stream = (byte[])good.Clone();
            for (var hit = random.Next(1, 12); hit > 0; hit--)
            {
                stream[random.Next(stream.Length)] = (byte)random.Next(256);
            }
            if (run % 3 == 0)
            {
                stream = stream[random.Next(stream.Length)..];
            }

            Assert.All(Read(stream, piece: random.Next(1, 5000)), tags => Assert.Contains(tags.DisplayTitle, sent));
        }
    }

    // ── Files a real program wrote ────────────────────────────

    [SkippableFact]
    public void The_tags_of_a_real_file_are_read()
    {
        Skip.IfNot(FfmpegSource.IsAvailable, "No ffmpeg program on this system: not in the tools folder of the test host and not on the path.");
        var path = Path.Combine(_folder, "real.ogg");
        var picture = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 };

        OggMaker.Make(path, seconds: 1, hertz: 440, "Night Drive", "The Band", PictureComment(picture)["METADATA_BLOCK_PICTURE=".Length..]);

        var tags = Assert.Single(Read(File.ReadAllBytes(path), piece: 333));
        Assert.Equal("The Band - Night Drive", tags.DisplayTitle);
        Assert.Equal(picture, tags.Picture);
    }
}

/// <summary>Makes a real Ogg file (FLAC in Ogg, which every ffmpeg build can write) with the ffmpeg program: a tone, with tags.</summary>
internal static class OggMaker
{
    public static void Make(string path, double seconds, int hertz, string title, string artist, string? pictureBase64 = null)
    {
        var info = new System.Diagnostics.ProcessStartInfo { FileName = FfmpegSource.Executable!, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        var seconds2 = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        List<string> arguments = ["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", $"sine=frequency={hertz}:duration={seconds2}:sample_rate=44100", "-ac", "2", "-metadata", $"title={title}", "-metadata", $"artist={artist}"];
        if (pictureBase64 is not null)
        {
            arguments.AddRange(["-metadata", $"METADATA_BLOCK_PICTURE={pictureBase64}"]);
        }
        arguments.AddRange(["-c:a", "flac", "-serial_offset", hertz.ToString(System.Globalization.CultureInfo.InvariantCulture), "-f", "ogg", path]);
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(info)!;
        var report = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"the Ogg file was not made: {report}");
    }
}
