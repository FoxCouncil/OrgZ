// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using OrgZ.Services.AudioOutput;

namespace OrgZ.Tests;

/// <summary>
/// The reader of the WAV stream that the decoder writes to its pipe. A pipe gives its bytes
/// in pieces of any size, so the stream here does the same: it hands out a set number of
/// bytes per read, down to one.
/// </summary>
public sealed class WavStreamReaderTests
{
    /// <summary>A stream that gives at most a set number of bytes per read, in turn from a list of sizes.</summary>
    private sealed class PiecesStream(byte[] bytes, params int[] pieces) : Stream
    {
        private int _at;
        private int _turn;

        public override int Read(Span<byte> buffer)
        {
            var piece = pieces[_turn++ % pieces.Length];
            var count = Math.Min(Math.Min(piece, buffer.Length), bytes.Length - _at);
            bytes.AsSpan(_at, count).CopyTo(buffer);
            _at += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A WAV stream as the decoder writes it to a pipe: sizes it cannot know are all ones. Sample n holds n * 1000 + its channel.</summary>
    private static byte[] WavStream(int channels, int rate, int frames, int bits = 32, bool tagsChunk = false, bool extensible = true)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(0xFFFFFFFF);
        writer.Write("WAVE"u8);

        writer.Write("fmt "u8);
        writer.Write(extensible ? 40 : 16);
        writer.Write((ushort)(extensible ? 0xFFFE : 1));
        writer.Write((ushort)channels);
        writer.Write(rate);
        writer.Write(rate * channels * bits / 8);
        writer.Write((ushort)(channels * bits / 8));
        writer.Write((ushort)bits);
        if (extensible)
        {
            writer.Write((ushort)22);
            writer.Write((ushort)bits);
            writer.Write(channels == 1 ? 4 : 3);
            writer.Write(new Guid("00000001-0000-0010-8000-00aa00389b71").ToByteArray());
        }

        if (tagsChunk)
        {
            // A chunk of an odd size, which is followed by one byte of padding.
            writer.Write("LIST"u8);
            writer.Write(7);
            writer.Write("INFOabc"u8);
            writer.Write((byte)0);
        }

        writer.Write("data"u8);
        writer.Write(0xFFFFFFFF);
        for (var frame = 0; frame < frames; frame++)
        {
            for (var channel = 0; channel < channels; channel++)
            {
                if (bits == 32)
                {
                    writer.Write(Sample(frame, channel));
                }
                else
                {
                    writer.Write((short)frame);
                }
            }
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static int Sample(int frame, int channel) => (frame * 1000) + channel - 5_000_000;

    private static byte[] ReadAll(WavStreamReader reader, int step)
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

    private static int[] Samples(byte[] pcm)
    {
        Assert.Equal(0, pcm.Length % 4);
        var samples = new int[pcm.Length / 4];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = BinaryPrimitives.ReadInt32LittleEndian(pcm.AsSpan(i * 4));
        }
        return samples;
    }

    public static TheoryData<int[]> PieceSizes => new()
    {
        new[] { 1 },
        new[] { 3 },
        new[] { 5, 1, 2 },
        new[] { 7, 64, 1 },
        new[] { 4096 },
    };

    [Theory]
    [MemberData(nameof(PieceSizes))]
    public void Two_channels_come_out_as_they_are_whatever_the_size_of_the_pieces(int[] pieces)
    {
        const int frames = 500;
        var reader = new WavStreamReader(new PiecesStream(WavStream(channels: 2, rate: 48000, frames), pieces));

        var samples = Samples(ReadAll(reader, step: 256));

        Assert.Equal(new AudioFormat { SampleRate = 48000, Channels = 2, BitsPerSample = 32, Encoding = AudioSampleEncoding.PcmSigned }, reader.Format);
        Assert.Equal(Enumerable.Range(0, frames).SelectMany(frame => new[] { Sample(frame, 0), Sample(frame, 1) }).ToArray(), samples);
    }

    [Theory]
    [MemberData(nameof(PieceSizes))]
    public void One_channel_comes_out_on_both_sides_with_no_sample_lost_or_cut_whatever_the_size_of_the_pieces(int[] pieces)
    {
        const int frames = 500;
        var reader = new WavStreamReader(new PiecesStream(WavStream(channels: 1, rate: 22050, frames), pieces));

        var samples = Samples(ReadAll(reader, step: 256));

        Assert.Equal(new AudioFormat { SampleRate = 22050, Channels = 2, BitsPerSample = 32, Encoding = AudioSampleEncoding.PcmSigned }, reader.Format);
        Assert.Equal(Enumerable.Range(0, frames).SelectMany(frame => new[] { Sample(frame, 0), Sample(frame, 0) }).ToArray(), samples);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_chunk_of_tags_before_the_sound_is_stepped_over_and_both_forms_of_the_format_are_read(bool tagsChunk, bool extensible)
    {
        var reader = new WavStreamReader(new PiecesStream(WavStream(channels: 2, rate: 44100, frames: 10, tagsChunk: tagsChunk, extensible: extensible), 9));

        var samples = Samples(ReadAll(reader, step: 64));

        Assert.Equal(44100, reader.Format.SampleRate);
        Assert.Equal(20, samples.Length);
        Assert.Equal(Sample(0, 0), samples[0]);
        Assert.Equal(Sample(9, 1), samples[^1]);
    }

    [Fact]
    public void The_format_is_not_known_before_the_first_sound()
    {
        var reader = new WavStreamReader(new PiecesStream(WavStream(channels: 2, rate: 44100, frames: 10), 4096));

        Assert.False(reader.HeaderRead);
        Assert.Throws<InvalidOperationException>(() => reader.Format);

        Assert.True(reader.Read(new byte[64]) > 0);
        Assert.True(reader.HeaderRead);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(30)]
    [InlineData(60)]
    public void A_stream_that_ends_before_its_first_sample_has_no_sound_and_no_failure_of_its_own(int length)
    {
        var whole = WavStream(channels: 2, rate: 44100, frames: 0);
        var reader = new WavStreamReader(new PiecesStream(whole[..Math.Min(length, whole.Length)], 7));

        Assert.Equal(0, reader.Read(new byte[64]));
        Assert.False(reader.HeaderRead);
        Assert.Null(reader.Failure);
    }

    [Fact]
    public void Bytes_that_are_not_a_WAV_stream_have_no_sound()
    {
        var reader = new WavStreamReader(new PiecesStream("this is the text of an error, not sound, and it is long enough"u8.ToArray(), 16));

        Assert.Equal(0, reader.Read(new byte[64]));
        Assert.False(reader.HeaderRead);
    }

    [Theory]
    [InlineData(6, 32, "6 channels of 32 bits")]
    [InlineData(2, 16, "2 channels of 16 bits")]
    public void Sound_in_a_form_that_was_not_asked_for_is_refused_with_the_reason(int channels, int bits, string expected)
    {
        var reader = new WavStreamReader(new PiecesStream(WavStream(channels, rate: 48000, frames: 10, bits: bits), 4096));

        Assert.Equal(0, reader.Read(new byte[256]));
        Assert.Contains(expected, reader.Failure);
    }
}
