// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using FoxRedbook;
using OrgZ.Services.AudioOutput;

namespace OrgZ.Tests;

/// <summary>
/// The two kinds of sound the playback engine opens: a track of a CD, read from a drive, and
/// a file, decoded by a real ffmpeg process. The CD tests use a stand-in drive whose every
/// sector holds its own number; the file tests write real WAV files whose every sample holds
/// its own number, so both can say exactly which sound came out.
/// </summary>
public sealed class PlaybackSourceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "OrgZ-PlaybackSource-" + Guid.NewGuid().ToString("N"));

    public PlaybackSourceTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose() => TestTemp.Delete(_folder);

    private static byte[] ReadAll(PcmReader reader)
    {
        using var all = new MemoryStream();
        var buffer = new byte[10000];
        int read;
        while ((read = reader.Read(buffer)) > 0)
        {
            all.Write(buffer, 0, read);
        }
        return all.ToArray();
    }

    // ── A track of a CD ───────────────────────────────────────

    /// <summary>A drive whose sector n is filled with the bytes of n, over and over.</summary>
    private sealed class NumberedDisc : IOpticalDrive
    {
        public List<(long Lba, int Count)> Reads { get; } = [];
        public long FailAtLba = -1;
        public bool Disposed { get; private set; }

        public DriveInquiry Inquiry => default;

        public Task<TableOfContents> ReadTocAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("Playback does not read the table of contents.");

        public Task<CdText?> ReadCdTextAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("Playback does not read CD-Text.");

        public Task<int> ReadSectorsAsync(long lba, int count, Memory<byte> buffer, ReadOptions flags = default, CancellationToken cancellationToken = default)
        {
            Assert.False(Disposed, "a read on a closed drive");
            Assert.Equal(ReadOptions.None, flags);
            Assert.True(buffer.Length >= count * CdConstants.SectorSize);
            Reads.Add((lba, count));

            if (FailAtLba >= 0 && lba + count > FailAtLba)
            {
                throw new OpticalDriveException("L-EC uncorrectable error");
            }

            for (var sector = 0; sector < count; sector++)
            {
                FillSector(buffer.Span.Slice(sector * CdConstants.SectorSize, CdConstants.SectorSize), lba + sector);
            }

            return Task.FromResult(count);
        }

        public void Dispose() => Disposed = true;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static void FillSector(Span<byte> sector, long lba)
    {
        for (var at = 0; at + 8 <= sector.Length; at += 8)
        {
            BinaryPrimitives.WriteInt64LittleEndian(sector[at..], lba);
        }
    }

    private static byte[] Sectors(long first, int count)
    {
        var bytes = new byte[count * CdConstants.SectorSize];
        for (var sector = 0; sector < count; sector++)
        {
            FillSector(bytes.AsSpan(sector * CdConstants.SectorSize, CdConstants.SectorSize), first + sector);
        }
        return bytes;
    }

    [Fact]
    public void A_CD_track_is_the_sectors_of_the_track_as_the_drive_gives_them()
    {
        var disc = new NumberedDisc();
        var track = new CdSource(() => disc, "test", startLba: 15000, sectorCount: 100);

        using var reader = track.Open(0);

        Assert.Equal(AudioFormat.CdDaStereo16, reader.Format);
        Assert.Equal(Sectors(15000, 100), ReadAll(reader));
        Assert.Null(reader.Failure);
    }

    [Fact]
    public void A_CD_track_is_never_read_past_its_last_sector()
    {
        var disc = new NumberedDisc();
        using var reader = new CdSource(() => disc, "test", startLba: 200, sectorCount: 37).Open(0);

        ReadAll(reader);

        Assert.Equal(200, disc.Reads[0].Lba);
        Assert.Equal(37, disc.Reads.Sum(read => read.Count));
        Assert.Equal(237, disc.Reads.Max(read => read.Lba + read.Count));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1000, 75)]
    [InlineData(2500, 187)]
    [InlineData(60000, 4500)]
    public void A_CD_track_opened_at_a_position_starts_at_the_sector_of_that_position(long positionMs, int sector)
    {
        var disc = new NumberedDisc();
        using var reader = new CdSource(() => disc, "test", startLba: 1000, sectorCount: 5000).Open(positionMs);

        var first = new byte[CdConstants.SectorSize];
        Assert.Equal(first.Length, reader.Read(first));

        Assert.Equal(Sectors(1000 + sector, 1), first);
    }

    [Fact]
    public void A_CD_track_opened_past_its_end_has_no_sound_and_no_failure()
    {
        var disc = new NumberedDisc();
        using var reader = new CdSource(() => disc, "test", startLba: 1000, sectorCount: 150).Open(60_000);

        Assert.Empty(ReadAll(reader));
        Assert.Null(reader.Failure);
        Assert.Empty(disc.Reads);
    }

    [Fact]
    public void A_sector_the_drive_cannot_read_ends_the_track_with_the_drives_reason()
    {
        var disc = new NumberedDisc { FailAtLba = 1040 };
        using var reader = new CdSource(() => disc, "test", startLba: 1000, sectorCount: 500).Open(0);

        var before = ReadAll(reader);

        // The reads before the bad place were given; then the reason, as the drive said it.
        Assert.True(before.Length > 0 && before.Length % CdConstants.SectorSize == 0);
        Assert.Equal(Sectors(1000, before.Length / CdConstants.SectorSize), before);
        Assert.Equal("L-EC uncorrectable error", reader.Failure);
    }

    [Fact]
    public void Closing_the_track_closes_the_drive()
    {
        var disc = new NumberedDisc();
        var reader = new CdSource(() => disc, "test", startLba: 0, sectorCount: 500).Open(0);
        reader.Read(new byte[100]);

        reader.Dispose();

        Assert.True(disc.Disposed);
    }

    [Theory]
    [InlineData("F:", 0, 15000)]
    [InlineData("F:", 182_450, 20_113)]
    [InlineData("/dev/sr0", 15000, 20000)]
    [InlineData("/dev/disk/by-id/usb-drive@1+2", 150, 75)]
    public void The_address_of_a_CD_track_gives_back_its_drive_and_its_sectors(string drive, long start, int sectors)
    {
        var address = CdSource.Address(drive, start, sectors);

        Assert.True(CdSource.TryParseAddress(address, out var readDrive, out var readStart, out var readSectors));
        Assert.Equal((drive, start, sectors), (readDrive, readStart, readSectors));
        Assert.NotNull(CdSource.FromAddress(address));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("cdda:///F:/")]
    [InlineData("cdda:///dev/sr0")]
    [InlineData("file:///Volumes/Audio%20CD/1%20Audio%20Track.aiff")]
    [InlineData("cdtrack:")]
    [InlineData("cdtrack:15000@F:")]
    [InlineData("cdtrack:15000+@F:")]
    [InlineData("cdtrack:+200@F:")]
    [InlineData("cdtrack:15000+200@")]
    [InlineData("cdtrack:-5+200@F:")]
    [InlineData("cdtrack:abc+200@F:")]
    public void Text_that_is_not_the_address_of_a_CD_track_names_no_track(string? text)
    {
        Assert.Null(CdSource.FromAddress(text));
    }

    // ── A file through ffmpeg ─────────────────────────────────

    private static void NeedsFfmpeg() => Skip.IfNot(FfmpegSource.IsAvailable, "No ffmpeg program on this system: not in the tools folder of the test host and not on the path.");

    /// <summary>A WAV whose sample number n holds n (left) and n + 1 (right), cut to the sample size.</summary>
    private string CountingWav(string name, int rate, int bits, int channels, int frames)
    {
        var width = bits / 8;
        var data = new byte[frames * channels * width];
        for (var frame = 0; frame < frames; frame++)
        {
            for (var channel = 0; channel < channels; channel++)
            {
                var value = frame + channel;
                var at = ((frame * channels) + channel) * width;
                data[at] = (byte)value;
                data[at + 1] = (byte)(value >> 8);
                if (width == 3)
                {
                    data[at + 2] = (byte)(value >> 16);
                }
            }
        }

        var path = Path.Combine(_folder, name);
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var writer = new BinaryWriter(file);
        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + data.Length);
        writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(rate);
        writer.Write(rate * channels * width);
        writer.Write((short)(channels * width));
        writer.Write((short)bits);
        writer.Write("data"u8.ToArray());
        writer.Write(data.Length);
        writer.Write(data);
        return path;
    }

    /// <summary>The 32-bit sample a counting WAV's value comes out as: the value in the top bits.</summary>
    private static int Expected(int value, int bits)
    {
        // The file holds the value cut to its sample size, as a signed number.
        var cut = bits == 16 ? (short)value : (value << 8) >> 8;
        return cut << (32 - bits);
    }

    private static (int Left, int Right) Frame(byte[] pcm, int frame)
        => (BinaryPrimitives.ReadInt32LittleEndian(pcm.AsSpan(frame * 8)), BinaryPrimitives.ReadInt32LittleEndian(pcm.AsSpan((frame * 8) + 4)));

    [SkippableTheory]
    [InlineData(44100, 16)]
    [InlineData(48000, 24)]
    [InlineData(96000, 24)]
    public void A_file_comes_out_as_32_bit_stereo_at_its_own_rate_with_every_sample_whole(int rate, int bits)
    {
        NeedsFfmpeg();
        var frames = rate / 2;
        var path = CountingWav($"count-{rate}-{bits}.wav", rate, bits, channels: 2, frames);

        using var reader = new FfmpegSource(path, rate).Open(0);
        var pcm = ReadAll(reader);

        Assert.Equal(new AudioFormat { SampleRate = rate, Channels = 2, BitsPerSample = 32, Encoding = AudioSampleEncoding.PcmSigned }, reader.Format);
        Assert.Null(reader.Failure);
        Assert.Equal(frames * 8, pcm.Length);
        for (var frame = 0; frame < frames; frame++)
        {
            Assert.Equal((Expected(frame, bits), Expected(frame + 1, bits)), Frame(pcm, frame));
        }
    }

    [SkippableFact]
    public void A_file_with_one_channel_comes_out_on_both()
    {
        NeedsFfmpeg();
        var path = CountingWav("mono.wav", 44100, 16, channels: 1, frames: 4410);

        using var reader = new FfmpegSource(path, 44100).Open(0);
        var pcm = ReadAll(reader);

        Assert.Equal(4410 * 8, pcm.Length);

        // ffmpeg puts one channel on two at the level that keeps the loudness, not the
        // sample values: the two sides are the same, and they follow the count.
        for (var frame = 0; frame < 4410; frame++)
        {
            var (left, right) = Frame(pcm, frame);
            Assert.Equal(left, right);
        }
        Assert.True(Frame(pcm, 4000).Left > Frame(pcm, 2000).Left && Frame(pcm, 2000).Left > Frame(pcm, 100).Left);
    }

    [SkippableTheory]
    [InlineData(250)]
    [InlineData(1000)]
    [InlineData(1333)]
    public void A_file_opened_at_a_position_starts_at_the_sample_of_that_position(int positionMs)
    {
        NeedsFfmpeg();
        const int rate = 48000;
        var path = CountingWav("seek.wav", rate, 24, channels: 2, frames: rate * 2);

        using var reader = new FfmpegSource(path, rate).Open(positionMs);
        var pcm = ReadAll(reader);

        var first = positionMs * rate / 1000;
        Assert.Equal((Expected(first, 24), Expected(first + 1, 24)), Frame(pcm, 0));
        Assert.Equal(((rate * 2) - first) * 8, pcm.Length);
    }

    [SkippableFact]
    public void A_file_that_is_not_there_has_no_sound_and_says_why()
    {
        NeedsFfmpeg();
        var missing = Path.Combine(_folder, "not here.flac");

        using var reader = new FfmpegSource(missing, 44100).Open(0);

        Assert.Empty(ReadAll(reader));
        Assert.Contains("not here.flac", reader.Failure);
    }

    [SkippableFact]
    public void A_file_that_is_not_sound_has_no_sound_and_says_why()
    {
        NeedsFfmpeg();
        var path = Path.Combine(_folder, "notes.flac");
        File.WriteAllText(path, "this is text, not a recording");

        using var reader = new FfmpegSource(path, 44100).Open(0);

        Assert.Empty(ReadAll(reader));
        Assert.False(string.IsNullOrWhiteSpace(reader.Failure));
    }

    [SkippableFact]
    public void Closing_a_file_in_the_middle_ends_its_decoder()
    {
        NeedsFfmpeg();
        var path = CountingWav("long.wav", 44100, 16, channels: 2, frames: 44100 * 60);
        var before = System.Diagnostics.Process.GetProcessesByName("ffmpeg").Select(p => p.Id).ToHashSet();

        var reader = new FfmpegSource(path, 44100).Open(0);
        Assert.Equal(4096, ReadExactly(reader, 4096));
        var mine = System.Diagnostics.Process.GetProcessesByName("ffmpeg").Where(p => !before.Contains(p.Id)).ToList();
        Assert.NotEmpty(mine);

        reader.Dispose();

        // The decoder had a minute of sound to give and was held by a full pipe: it is gone now.
        Assert.All(mine, process => Assert.True(process.WaitForExit(5000), $"ffmpeg {process.Id} is still running"));
    }

    private static int ReadExactly(PcmReader reader, int count)
    {
        var buffer = new byte[count];
        var total = 0;
        while (total < count)
        {
            var read = reader.Read(buffer.AsSpan(total));
            if (read <= 0)
            {
                break;
            }
            total += read;
        }
        return total;
    }
}
