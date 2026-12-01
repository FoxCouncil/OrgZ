// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using FoxRedbook;
using OrgZ.Services.AudioOutput;
using OrgZ.Services.AudioVisualization;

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

    private static byte[] ReadAll(PcmReader reader, int step = 10000)
    {
        using var all = new MemoryStream();
        var buffer = new byte[step];
        int read;
        while ((read = reader.Read(buffer)) > 0)
        {
            all.Write(buffer, 0, read);
        }
        return all.ToArray();
    }

    // ── A track of a CD ───────────────────────────────────────

    /// <summary>A drive whose sector n is filled with the bytes of n, over and over.</summary>
    private sealed class NumberedDisc(List<(long Lba, int Count)>? reads = null) : IOpticalDrive
    {
        public List<(long Lba, int Count)> Reads { get; } = reads ?? [];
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

    [Fact]
    public void The_drive_is_given_back_when_the_last_sector_is_read_and_the_rest_still_comes()
    {
        var disc = new NumberedDisc();
        using var reader = new CdSource(() => disc, "test", startLba: 500, sectorCount: 20).Open(0);
        var first = new byte[15 * CdConstants.SectorSize];
        for (var at = 0; at < first.Length;)
        {
            at += reader.Read(first.AsSpan(at));
        }
        Assert.False(disc.Disposed);

        var next = new byte[100];
        Assert.Equal(next.Length, reader.Read(next));
        Assert.True(disc.Disposed);

        byte[] all = [.. first, .. next, .. ReadAll(reader)];
        Assert.Equal(Sectors(500, 20), all);
        Assert.Null(reader.Failure);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10_000)]
    public void A_CD_track_tells_the_length_of_the_whole_track_wherever_it_is_opened(long positionMs)
    {
        using var reader = new CdSource(() => new NumberedDisc(), "test", startLba: 1000, sectorCount: (75 * 60) + 30).Open(positionMs);

        Assert.Equal(60_400, reader.DurationMs);
        Assert.False(reader.DurationIsEstimate);
    }

    /// <summary>An output that keeps every byte and makes no sound. It is no clock: the bus keeps real time.</summary>
    private sealed class ByteSink : IAudioSink
    {
        private readonly MemoryStream _all = new();

        public string Id => "bytes";
        public string DisplayName => "Bytes";
        public AudioFormat? CurrentFormat { get; private set; }
        public float Volume { get; set; } = 1f;
        public bool IsMuted { get; set; }
        public bool IsOpen => CurrentFormat.HasValue;
        public bool ProvidesClock => false;

        public byte[] All()
        {
            lock (_all)
            {
                return _all.ToArray();
            }
        }

        public void Open(AudioFormat format) => CurrentFormat = format;

        public void Close() => CurrentFormat = null;

        public void Write(ReadOnlySpan<byte> pcm)
        {
            lock (_all)
            {
                _all.Write(pcm);
            }
        }

        public void Pause()
        {
        }

        public void Resume()
        {
        }

        public void Flush()
        {
        }

        public void Drain()
        {
        }

        public void Dispose() => Close();
    }

    /// <summary>
    /// Two tracks of a disc that run into each other, from a drive that only one at a time
    /// can have open, as some systems have it. The drive reads on from the last sector of
    /// the first to the first sector of the second and never goes back.
    /// </summary>
    [Fact]
    public void Two_tracks_of_a_disc_follow_each_other_sector_by_sector_from_a_drive_only_one_can_open()
    {
        const int FirstTrack = 75 * 5;
        const int SecondTrack = 75;
        var reads = new List<(long Lba, int Count)>();
        NumberedDisc? open = null;
        var refused = 0;

        IOpticalDrive OpenDrive()
        {
            lock (reads)
            {
                if (open is { Disposed: false })
                {
                    refused++;
                    throw new OpticalDriveException("The drive is in use.");
                }
                return open = new NumberedDisc(reads);
            }
        }

        using var bus = new AudioSinkBus();
        var sink = new ByteSink();
        bus.Add(sink);
        using var tap = new AudioTap(bus);
        using var engine = new PcmPlaybackEngine(bus, tap);
        using var ended = new ManualResetEventSlim();
        var started = 0;
        string? error = null;
        engine.NextStarted += (_, _) => started++;
        engine.EndReached += _ => ended.Set();
        engine.EncounteredError += (_, message) =>
        {
            error = message;
            ended.Set();
        };

        var first = new CdSource(OpenDrive, "test", startLba: 15000, sectorCount: FirstTrack);
        engine.Play(first);
        Assert.True(engine.SetNext(first, new CdSource(OpenDrive, "test", startLba: 15000 + FirstTrack, sectorCount: SecondTrack)));
        Assert.True(ended.Wait(TimeSpan.FromSeconds(20)), "the disc did not end");

        Assert.Null(error);
        Assert.Equal(1, started);
        Assert.Equal(0, refused);
        Assert.Equal(Sectors(15000, FirstTrack + SecondTrack), sink.All());
        var position = 15000L;
        foreach (var (lba, count) in reads)
        {
            Assert.Equal(position, lba);
            position += count;
        }
    }

    [Fact]
    public void A_disc_track_is_opened_after_the_one_before_it_has_been_read_and_anything_else_well_before()
    {
        var disc = new CdSource(() => new NumberedDisc(), "test", 0, 100);
        Assert.InRange(disc.OpenAheadMs, 1000, disc.ReadAheadMs - 500);

        // macOS plays a disc's tracks as files, with the same read-ahead.
        var discFile = FfmpegSource.ForFile("1 Audio Track.aiff", readAheadMs: CdSource.ReadAhead);
        Assert.Equal(disc.OpenAheadMs, discFile.OpenAheadMs);

        Assert.Equal(10_000, FfmpegSource.ForFile("song.flac").OpenAheadMs);
        Assert.Equal(10_000, FfmpegSource.ForAddress("http://127.0.0.1:7391/stream/1", readAheadMs: 1500).OpenAheadMs);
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

    /// <summary>The decoder process that this reader started, and no other one that runs on the computer.</summary>
    private static System.Diagnostics.Process DecoderOf(PcmReader reader)
        => System.Diagnostics.Process.GetProcessById(Assert.IsType<FfmpegSource.Reader>(reader).DecoderId);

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

        using var reader = FfmpegSource.ForFile(path).Open(0);
        var pcm = ReadAll(reader);

        Assert.Equal(new AudioFormat { SampleRate = rate, Channels = 2, BitsPerSample = 32, Encoding = AudioSampleEncoding.PcmSigned }, reader.Format);
        Assert.Null(reader.Failure);
        Assert.Equal(frames * 8, pcm.Length);
        for (var frame = 0; frame < frames; frame++)
        {
            Assert.Equal((Expected(frame, bits), Expected(frame + 1, bits)), Frame(pcm, frame));
        }
    }

    [SkippableTheory]
    [InlineData(22050, 16)]
    [InlineData(48000, 24)]
    public void A_file_with_one_channel_comes_out_on_both_sides_with_every_sample_whole(int rate, int bits)
    {
        NeedsFfmpeg();
        var frames = rate / 4;
        var path = CountingWav($"mono-{rate}-{bits}.wav", rate, bits, channels: 1, frames);

        using var reader = FfmpegSource.ForFile(path).Open(0);
        var pcm = ReadAll(reader, step: 1001);   // a read size that cuts samples in two

        Assert.Equal(new AudioFormat { SampleRate = rate, Channels = 2, BitsPerSample = 32, Encoding = AudioSampleEncoding.PcmSigned }, reader.Format);
        Assert.Equal(frames * 8, pcm.Length);
        for (var frame = 0; frame < frames; frame++)
        {
            Assert.Equal((Expected(frame, bits), Expected(frame, bits)), Frame(pcm, frame));
        }
    }

    [SkippableFact]
    public void A_file_with_six_channels_comes_out_as_two()
    {
        NeedsFfmpeg();
        const int rate = 48000;
        var path = CountingWav("six.wav", rate, 16, channels: 6, frames: rate / 2);

        using var reader = FfmpegSource.ForFile(path).Open(0);
        var pcm = ReadAll(reader);

        Assert.Null(reader.Failure);
        Assert.Equal(2, reader.Format.Channels);
        Assert.Equal(rate, reader.Format.SampleRate);
        Assert.Equal(rate / 2 * 8, pcm.Length);
    }

    [SkippableTheory]
    [InlineData(0)]
    [InlineData(1333)]
    public void A_file_tells_how_long_it_is_from_its_start_wherever_it_was_opened(int positionMs)
    {
        NeedsFfmpeg();
        const int rate = 48000;
        var path = CountingWav("length.wav", rate, 16, channels: 2, frames: rate * 3 / 2);

        using var reader = FfmpegSource.ForFile(path).Open(positionMs);
        ReadAll(reader);

        Assert.Equal(1500, reader.DurationMs);
        Assert.False(reader.DurationIsEstimate);
    }

    [Theory]
    [InlineData("[info]   Duration: 00:03:45.12, start: 0.025057, bitrate: 194 kb/s", 225_120L)]
    [InlineData("  Duration: 01:02:03.5, bitrate: 48 kb/s", 3_723_500L)]
    [InlineData("[info]   Duration: 00:00:00.04, start: 0.000000", 40L)]
    [InlineData("[info]   Duration: N/A, bitrate: 39 kb/s", null)]
    [InlineData("[info]   Stream #0:0: Audio: mp3 (mp3float), 44100 Hz, stereo, fltp, 192 kb/s", null)]
    public void The_length_is_read_from_the_decoders_report(string line, long? expectedMs)
    {
        Assert.Equal(expectedMs, FfmpegSource.ParseDuration(line));
    }

    [Theory]
    [InlineData("[in#0 @ 000001f5] [error] Error opening input: No such file or directory", "Error opening input: No such file or directory")]
    [InlineData("[error] Error opening input file notes.flac.", "Error opening input file notes.flac.")]
    [InlineData("[fatal] Stream map '0:a:0' matches no streams.", "Stream map '0:a:0' matches no streams.")]
    [InlineData("[info]   Duration: 00:03:45.12", null)]
    [InlineData("[mp3 @ 000001] [warning] Estimating duration from bitrate, this may be inaccurate", null)]
    public void What_went_wrong_is_read_from_the_decoders_report_without_its_marks(string line, string? expected)
    {
        Assert.Equal(expected, FfmpegSource.ParseProblem(line));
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

        using var reader = FfmpegSource.ForFile(path).Open(positionMs);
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

        using var reader = FfmpegSource.ForFile(missing).Open(0);

        Assert.Empty(ReadAll(reader));
        Assert.Contains("not here.flac", reader.Failure);
    }

    [SkippableFact]
    public void A_file_that_is_not_sound_has_no_sound_and_says_why()
    {
        NeedsFfmpeg();
        var path = Path.Combine(_folder, "notes.flac");
        File.WriteAllText(path, "this is text, not a recording");

        using var reader = FfmpegSource.ForFile(path).Open(0);

        Assert.Empty(ReadAll(reader));
        Assert.False(string.IsNullOrWhiteSpace(reader.Failure));
    }

    [SkippableFact]
    public void A_file_with_no_sound_in_it_has_no_sound_and_says_why()
    {
        NeedsFfmpeg();

        // A real picture file: the decoder opens it, and finds no audio stream to play.
        var path = Path.Combine(_folder, "cover.png");
        File.WriteAllBytes(path, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="));

        using var reader = FfmpegSource.ForFile(path).Open(0);

        Assert.Empty(ReadAll(reader));
        Assert.False(string.IsNullOrWhiteSpace(reader.Failure));
    }

    // ── A file at a web address ───────────────────────────────

    private (LoopbackMediaSite Site, int Rate, int Frames) CountingSite()
    {
        const int rate = 48000;
        var frames = rate * 2;
        var path = CountingWav("web.wav", rate, 24, channels: 2, frames);
        return (new LoopbackMediaSite(File.ReadAllBytes(path), "audio/wav"), rate, frames);
    }

    private static void AssertCounts(byte[] pcm, int firstFrame, int frames, int bits)
    {
        Assert.Equal(frames * 8, pcm.Length);
        for (var frame = 0; frame < frames; frame++)
        {
            Assert.Equal((Expected(firstFrame + frame, bits), Expected(firstFrame + frame + 1, bits)), Frame(pcm, frame));
        }
    }

    [SkippableFact]
    public void A_file_at_a_web_address_plays_whole_and_the_server_is_told_a_browser_asks()
    {
        NeedsFfmpeg();
        var (site, _, frames) = CountingSite();
        using var _site = site;

        using var reader = FfmpegSource.ForAddress(site.Url("/file"), readAheadMs: 0).Open(0);
        var pcm = ReadAll(reader);

        Assert.Null(reader.Failure);
        AssertCounts(pcm, 0, frames, 24);

        var requests = site.Requests();
        Assert.NotEmpty(requests);
        Assert.All(requests, request =>
        {
            Assert.StartsWith("Mozilla/5.0 ", request.UserAgent);
            Assert.DoesNotContain("OrgZ", request.UserAgent, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Lavf", request.UserAgent, StringComparison.OrdinalIgnoreCase);
        });
    }

    [SkippableFact]
    public void A_web_address_opened_at_a_position_starts_at_that_sample_and_does_not_fetch_the_file_from_its_start()
    {
        NeedsFfmpeg();
        var (site, rate, frames) = CountingSite();
        using var _site = site;

        using var reader = FfmpegSource.ForAddress(site.Url("/file"), readAheadMs: 0).Open(1500);
        var pcm = ReadAll(reader);

        var first = rate * 3 / 2;
        AssertCounts(pcm, first, frames - first, 24);

        // The sound from 1.5 s on was asked for by its place in the file.
        Assert.Contains(site.Requests(), request => request.Range is { } range && range.StartsWith("bytes=", StringComparison.Ordinal) && !range.StartsWith("bytes=0-", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void A_web_address_that_sends_the_player_on_five_times_plays()
    {
        NeedsFfmpeg();
        var (site, _, frames) = CountingSite();
        using var _site = site;

        using var reader = FfmpegSource.ForAddress(site.Url("/hop/5"), readAheadMs: 0).Open(0);
        var pcm = ReadAll(reader);

        Assert.Null(reader.Failure);
        AssertCounts(pcm, 0, frames, 24);
    }

    /// <summary>Sample number <paramref name="index"/> of the noise sound: a 24-bit value that looks random and is the same each time.</summary>
    private static int Noise(int index) => ((int)(unchecked((uint)index * 2654435761u) ^ 0x5bd1e995u) << 8) >> 8;

    private static void AssertNoise(byte[] pcm, int frames)
    {
        Assert.Equal(frames * 8, pcm.Length);
        for (var frame = 0; frame < frames; frame++)
        {
            Assert.Equal((Noise(frame * 2) << 8, Noise((frame * 2) + 1) << 8), Frame(pcm, frame));
        }
    }

    /// <summary>
    /// Four seconds of noise as a FLAC file, made by the decoder program itself. FLAC keeps
    /// every sample, and it is read from front to back as most music and podcast files
    /// are: a decoder that loses its connection in the middle has no way on but to ask
    /// again. Noise, because a sound with a pattern packs down to a file too small to break.
    /// </summary>
    private (byte[] Flac, int Rate, int Frames) NoiseFlac()
    {
        const int rate = 48000;
        var frames = rate * 4;

        var data = new byte[frames * 6];
        for (var sample = 0; sample < frames * 2; sample++)
        {
            var value = Noise(sample);
            data[sample * 3] = (byte)value;
            data[(sample * 3) + 1] = (byte)(value >> 8);
            data[(sample * 3) + 2] = (byte)(value >> 16);
        }

        var wav = Path.Combine(_folder, "web-source.wav");
        using (var file = new FileStream(wav, FileMode.Create, FileAccess.Write))
        using (var writer = new BinaryWriter(file))
        {
            writer.Write("RIFF"u8.ToArray());
            writer.Write(36 + data.Length);
            writer.Write("WAVE"u8.ToArray());
            writer.Write("fmt "u8.ToArray());
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)2);
            writer.Write(rate);
            writer.Write(rate * 6);
            writer.Write((short)6);
            writer.Write((short)24);
            writer.Write("data"u8.ToArray());
            writer.Write(data.Length);
            writer.Write(data);
        }

        var flac = Path.Combine(_folder, "web.flac");

        var info = new System.Diagnostics.ProcessStartInfo { FileName = FfmpegSource.Executable!, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-v", "error", "-nostdin", "-y", "-i", wav, "-c:a", "flac", "-compression_level", "0", flac })
        {
            info.ArgumentList.Add(argument);
        }
        using var process = System.Diagnostics.Process.Start(info)!;
        var report = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"the FLAC file was not made: {report}");

        return (File.ReadAllBytes(flac), rate, frames);
    }

    [SkippableFact]
    public void A_connection_that_is_reset_in_the_middle_is_made_again_where_it_broke_and_no_sample_is_lost()
    {
        NeedsFfmpeg();
        var (flac, _, frames) = NoiseFlac();
        using var site = new LoopbackMediaSite(flac, "audio/flac");
        Assert.True(flac.Length > 600_000, $"the file has {flac.Length} bytes: too small to break in the middle");
        site.BreakNextAnswerAfter(300_000);

        using var reader = FfmpegSource.ForAddress(site.Url("/file"), readAheadMs: 0).Open(0);
        var pcm = ReadAll(reader);

        Assert.Null(reader.Failure);
        AssertNoise(pcm, frames);

        // The second request asked for the rest, not for the file from its start.
        var requests = site.Requests();
        Assert.True(requests.Count >= 2, "the file was fetched with one request: the connection did not break");
        Assert.Contains(requests.Skip(1), request => request.Range is { } range && !range.StartsWith("bytes=0-", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void When_the_server_cannot_give_a_part_of_the_file_a_reset_connection_ends_the_sound_and_does_not_start_it_again()
    {
        NeedsFfmpeg();
        var (flac, _, frames) = NoiseFlac();
        using var site = new LoopbackMediaSite(flac, "audio/flac") { Ranges = false };
        site.BreakNextAnswerAfter(300_000);

        using var reader = FfmpegSource.ForAddress(site.Url("/file"), readAheadMs: 0).Open(0);
        var pcm = ReadAll(reader);

        // The sound up to the break, each sample once and in its place; nothing after it.
        var got = pcm.Length / 8;
        Assert.InRange(got, 1, frames - 1);
        AssertNoise(pcm, got);
    }

    [SkippableFact]
    public void A_web_address_with_no_file_has_no_sound_and_says_why()
    {
        NeedsFfmpeg();
        var (site, _, _) = CountingSite();
        using var _site = site;

        using var reader = FfmpegSource.ForAddress(site.Url("/gone"), readAheadMs: 0).Open(0);

        Assert.Empty(ReadAll(reader));
        Assert.Contains("404", reader.Failure);
    }

    /// <summary>
    /// A server on this computer that speaks TLS with a certificate nobody vouches for, and
    /// would give a good sound file to a player that does not mind.
    /// </summary>
    [SkippableFact]
    public async Task A_server_whose_certificate_nobody_vouches_for_is_refused_and_nothing_is_fetched_from_it()
    {
        NeedsFfmpeg();
        var wav = File.ReadAllBytes(CountingWav("tls.wav", 48000, 16, channels: 2, frames: 4800));

        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=127.0.0.1", key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        var names = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
        names.AddIpAddress(System.Net.IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        using var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(made.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);

        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var connections = 0;
        var requests = 0;
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                System.Net.Sockets.TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch (Exception)
                {
                    return;   // the test is over
                }

                Interlocked.Increment(ref connections);
                using (client)
                {
                    try
                    {
                        await using var tls = new System.Net.Security.SslStream(client.GetStream());
                        await tls.AuthenticateAsServerAsync(certificate);
                        if (await tls.ReadAsync(new byte[4096]) > 0)
                        {
                            Interlocked.Increment(ref requests);
                            await tls.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nContent-Length: {wav.Length}\r\nConnection: close\r\n\r\n"));
                            await tls.WriteAsync(wav);
                        }
                    }
                    catch (Exception)
                    {
                        // The player broke off at the certificate.
                    }
                }
            }
        });

        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            using var reader = FfmpegSource.ForAddress($"https://127.0.0.1:{port}/file.wav", readAheadMs: 0).Open(0);

            Assert.Empty(ReadAll(reader));
            Assert.False(string.IsNullOrWhiteSpace(reader.Failure));
        }
        finally
        {
            listener.Stop();
        }
        await serving.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(Volatile.Read(ref connections) > 0, "the player did not connect: this test proved nothing");
        Assert.Equal(0, Volatile.Read(ref requests));
    }

    [Theory]
    [InlineData("/etc/ssl/certs/ca-certificates.crt", "/etc/ssl/certs/ca-certificates.crt")]
    [InlineData("/etc/pki/ca-trust/extracted/pem/tls-ca-bundle.pem|/etc/pki/tls/certs/ca-bundle.crt", "/etc/pki/ca-trust/extracted/pem/tls-ca-bundle.pem")]
    [InlineData("/etc/ssl/ca-bundle.pem", "/etc/ssl/ca-bundle.pem")]
    [InlineData("/home/fox/certs.pem", null)]
    public void The_decoder_is_given_the_certificate_file_of_the_distribution(string present, string? expected)
    {
        var files = present.Split('|');

        Assert.Equal(expected, FfmpegSource.LinuxCertificateFile(_ => null, files.Contains));
    }

    [Theory]
    [InlineData("SSL_CERT_FILE")]
    [InlineData("SSL_CERT_DIR")]
    public void Where_the_person_has_set_the_certificates_is_left_alone(string variable)
    {
        Assert.Null(FfmpegSource.LinuxCertificateFile(name => name == variable ? "/opt/company/certs" : null, _ => true));
    }

    [Theory]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("ftp://example.invalid/a.mp3")]
    [InlineData("concat:a.mp3|b.mp3")]
    [InlineData("a.mp3")]
    public void An_address_that_is_not_a_web_address_is_refused(string address)
    {
        Assert.Throws<ArgumentException>(() => FfmpegSource.ForAddress(address, readAheadMs: 0));
    }

    // ── A live stream handed to the decoder ───────────────────

    [SkippableFact]
    public async Task A_live_stream_comes_out_whole_and_ends_when_the_stream_ends()
    {
        NeedsFfmpeg();
        const int rate = 44100;
        var bytes = File.ReadAllBytes(CountingWav("live.wav", rate, 16, channels: 2, frames: rate));
        var pipe = new AudioPipe();
        var feeding = Task.Run(() =>
        {
            for (var at = 0; at < bytes.Length; at += 3000)
            {
                Assert.True(pipe.Write(bytes[at..Math.Min(bytes.Length, at + 3000)], CancellationToken.None));
            }
            pipe.Complete();
        });

        var source = FfmpegSource.ForLive(pipe, readAheadMs: 0);
        using var reader = source.Open(0);
        var pcm = ReadAll(reader);

        Assert.False(source.CanSeek);
        Assert.Null(reader.Failure);
        await feeding.WaitAsync(TimeSpan.FromSeconds(5));
        AssertCounts(pcm, 0, rate, 16);
    }

    [SkippableFact]
    public async Task Closing_a_live_stream_ends_its_decoder_though_the_stream_goes_on()
    {
        NeedsFfmpeg();
        // A station that is still on the air: a minute of sound, fed for as long as the pipe takes it.
        var bytes = File.ReadAllBytes(CountingWav("live-open.wav", 44100, 16, channels: 2, frames: 44100 * 60));
        var pipe = new AudioPipe();
        using var onAir = new CancellationTokenSource();
        var station = Task.Run(() =>
        {
            for (var at = 0; at < bytes.Length; at += 8192)
            {
                if (!pipe.Write(bytes[at..Math.Min(bytes.Length, at + 8192)], onAir.Token))
                {
                    return;
                }
            }
        });

        var reader = FfmpegSource.ForLive(pipe, readAheadMs: 0).Open(0);
        Assert.Equal(4096, ReadExactly(reader, 4096));
        using var decoder = DecoderOf(reader);
        Assert.False(decoder.HasExited);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        reader.Dispose();

        Assert.True(clock.ElapsedMilliseconds < 2500, $"closing took {clock.ElapsedMilliseconds} ms");
        Assert.True(decoder.WaitForExit(5000), "the decoder is still running");
        Assert.False(pipe.IsCompleted);

        onAir.Cancel();
        await station.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_live_stream_waits_for_its_whole_read_ahead_and_a_file_for_a_little()
    {
        Assert.Equal(3000, FfmpegSource.ForLive(new AudioPipe(), readAheadMs: 3000).PrerollMs);
        Assert.Equal(300, FfmpegSource.ForAddress("http://127.0.0.1/a.mp3", readAheadMs: 3000).PrerollMs);
        Assert.Equal(0, FfmpegSource.ForFile("a.mp3").PrerollMs);
    }

    [SkippableFact]
    public void Closing_a_file_in_the_middle_ends_its_decoder()
    {
        NeedsFfmpeg();
        var path = CountingWav("long.wav", 44100, 16, channels: 2, frames: 44100 * 60);

        var reader = FfmpegSource.ForFile(path).Open(0);
        Assert.Equal(4096, ReadExactly(reader, 4096));
        using var decoder = DecoderOf(reader);
        Assert.False(decoder.HasExited);

        reader.Dispose();

        // The decoder had a minute of sound to give and was held by a full pipe: it is gone now.
        Assert.True(decoder.WaitForExit(5000), "the decoder is still running");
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
