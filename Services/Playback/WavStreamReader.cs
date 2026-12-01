// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using OrgZ.Services.AudioOutput;

namespace OrgZ.Services;

/// <summary>
/// Reads the WAV stream the decoder writes: the header says the sample rate and the channel
/// count, and the samples follow with no known end. What comes out is always two channels
/// of 32 bits: sound with one channel is written to both sides, each sample as it is.
///
/// The stream is a pipe, so a read can give any number of bytes: the header, and a sample
/// of one-channel sound, can come in pieces.
/// </summary>
internal sealed class WavStreamReader(Stream stream)
{
    private AudioFormat _format;
    private bool _headerRead;
    private bool _oneChannel;
    private readonly byte[] _carry = new byte[4];
    private int _carryLength;

    /// <summary>True when the first sample is next: <see cref="Format"/> is known.</summary>
    public bool HeaderRead => _headerRead;

    public AudioFormat Format => _headerRead ? _format : throw new InvalidOperationException("The format is known after the first sound was read.");

    /// <summary>Why the stream cannot be played, when its header said something that was not asked for.</summary>
    public string? Failure { get; private set; }

    /// <summary>
    /// Reads sound into <paramref name="buffer"/>; waits for at least one frame. 0 is the end
    /// of the stream: also when it ended before its first sample, or is not a WAV stream.
    /// </summary>
    public int Read(Span<byte> buffer)
    {
        if (!_headerRead && !ReadHeader())
        {
            return 0;
        }

        return _oneChannel ? ReadOneChannel(buffer) : stream.Read(buffer);
    }

    /// <summary>One channel in, two out: each sample is written twice, as it is.</summary>
    private int ReadOneChannel(Span<byte> buffer)
    {
        if (buffer.Length < 16)
        {
            throw new ArgumentException("The buffer must hold two frames or more.", nameof(buffer));
        }

        var half = (buffer.Length / 2) & ~3;

        while (true)
        {
            _carry.AsSpan(0, _carryLength).CopyTo(buffer);
            var read = stream.Read(buffer[_carryLength..half]);
            if (read <= 0)
            {
                return 0;
            }

            // The bytes of a sample that is not whole yet wait for the next read.
            var total = _carryLength + read;
            var samples = total / 4;
            _carryLength = total % 4;
            buffer.Slice(samples * 4, _carryLength).CopyTo(_carry);

            if (samples == 0)
            {
                continue;
            }

            // From the last sample to the first, so no sample is written over before it is read.
            for (var sample = samples - 1; sample >= 0; sample--)
            {
                var value = BinaryPrimitives.ReadInt32LittleEndian(buffer[(sample * 4)..]);
                BinaryPrimitives.WriteInt32LittleEndian(buffer[(sample * 8)..], value);
                BinaryPrimitives.WriteInt32LittleEndian(buffer[((sample * 8) + 4)..], value);
            }

            return samples * 8;
        }
    }

    /// <summary>
    /// Reads the start of the stream up to its first sample. False when the stream ended
    /// first (the decoder could not open the sound) or is not what was asked for.
    /// </summary>
    private bool ReadHeader()
    {
        Span<byte> head = stackalloc byte[12];
        if (!ReadExactly(head) || !head[..4].SequenceEqual("RIFF"u8) || !head[8..].SequenceEqual("WAVE"u8))
        {
            return false;
        }

        var haveFormat = false;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> body = stackalloc byte[64];
        Span<byte> waste = stackalloc byte[256];

        while (true)
        {
            if (!ReadExactly(chunk))
            {
                return false;
            }

            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);

            if (chunk[..4].SequenceEqual("data"u8))
            {
                _headerRead = haveFormat;
                return haveFormat;
            }

            if (chunk[..4].SequenceEqual("fmt "u8))
            {
                if (size < 16 || size > body.Length)
                {
                    return false;
                }

                var format = body[..(int)size];
                if (!ReadExactly(format))
                {
                    return false;
                }

                var channels = BinaryPrimitives.ReadUInt16LittleEndian(format[2..]);
                var sampleRate = BinaryPrimitives.ReadInt32LittleEndian(format[4..]);
                var bits = BinaryPrimitives.ReadUInt16LittleEndian(format[14..]);
                if (channels is not (1 or 2) || bits != 32 || sampleRate <= 0)
                {
                    Failure = $"The decoder gave {channels} channels of {bits} bits at {sampleRate} Hz; 1 or 2 channels of 32 bits were asked for.";
                    return false;
                }

                _oneChannel = channels == 1;
                _format = new AudioFormat { SampleRate = sampleRate, Channels = 2, BitsPerSample = 32, Encoding = AudioSampleEncoding.PcmSigned };
                haveFormat = true;
                continue;
            }

            // A chunk that is not needed (a list of tags): step over it. Chunks are padded to an even size.
            long skip = size + (size & 1);
            while (skip > 0)
            {
                var step = waste[..(int)Math.Min(skip, waste.Length)];
                if (!ReadExactly(step))
                {
                    return false;
                }
                skip -= step.Length;
            }
        }
    }

    private bool ReadExactly(Span<byte> destination)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = stream.Read(destination[total..]);
            if (read <= 0)
            {
                return false;
            }
            total += read;
        }
        return true;
    }
}
