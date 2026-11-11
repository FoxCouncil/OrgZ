// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.Podcast;

namespace OrgZ.Tests;

/// <summary>
/// The length a podcast episode carries onto a device. An episode whose tags would not read went
/// over with a length of zero: the iPod showed 0:00 and could not scrub it. The feed's stated
/// length and the file that lands on the device are both asked before zero is written.
/// </summary>
public sealed class EpisodeLengthTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("orgz-eplen-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>A real WAV of the given length that TagLib can measure.</summary>
    private string MakeWav(string name, int seconds)
    {
        var path = Path.Combine(_dir, name);
        const int rate = 8000;
        int dataBytes = rate * 2 * seconds;

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var w = new BinaryWriter(fs);
        w.Write("RIFF"u8.ToArray());
        w.Write(36 + dataBytes);
        w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray());
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(rate);
        w.Write(rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8.ToArray());
        w.Write(dataBytes);
        w.Write(new byte[dataBytes]);
        return path;
    }

    [Theory]
    [InlineData(1_800_000, 0, 1_800_000)]       // the file knows: use it
    [InlineData(1_800_000, 999, 1_800_000)]     // the file wins over the feed
    [InlineData(0, 1800, 1_800_000)]            // tags would not read: the feed's length
    [InlineData(-5, 1800, 1_800_000)]
    [InlineData(0, 0, 0)]                       // nobody knows
    [InlineData(0, -1, 0)]
    public void The_files_own_length_comes_first_then_the_feeds(int fromFileMs, int feedSeconds, int expected)
    {
        Assert.Equal(expected, EpisodeLength.Milliseconds(fromFileMs, feedSeconds));
    }

    [Fact]
    public void A_feed_length_too_long_for_the_field_does_not_wrap_negative()
    {
        Assert.Equal(int.MaxValue, EpisodeLength.Milliseconds(0, int.MaxValue));
    }

    [Fact]
    public void A_known_length_is_kept_and_the_file_is_not_read()
    {
        Assert.Equal(1234, EpisodeLength.OrMeasured(1234, Path.Combine(_dir, "does-not-exist.m4a")));
    }

    [Fact]
    public void An_unknown_length_is_measured_from_the_file_on_the_device()
    {
        var onDevice = MakeWav("episode.wav", seconds: 3);

        Assert.InRange(EpisodeLength.OrMeasured(0, onDevice), 2900, 3100);
    }

    [Fact]
    public void A_file_that_cannot_be_measured_gives_zero_and_does_not_throw()
    {
        var broken = Path.Combine(_dir, "broken.m4a");
        File.WriteAllText(broken, "not audio");

        Assert.Equal(0, EpisodeLength.OrMeasured(0, broken));
        Assert.Equal(0, EpisodeLength.OrMeasured(0, Path.Combine(_dir, "missing.m4a")));
    }
}
