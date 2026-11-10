// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Helpers;

namespace OrgZ.Tests;

/// <summary>
/// A tag write changes a COPY of the track and swaps it in when it is complete. TagLib saves in
/// place and moves the whole audio payload when the new tag does not fit, so a crash or a pulled
/// drive during an in-place save truncates the user's only copy of the track.
/// </summary>
public sealed class AtomicFileMutateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("orgz-mutate-").FullName;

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

    private string MakeFile(string name, string contents)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, contents);
        return path;
    }

    /// <summary>A real WAV that TagLib can open and tag.</summary>
    private string MakeWav(string name = "track.wav")
    {
        var path = Path.Combine(_dir, name);
        const int dataBytes = 64;

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var w = new BinaryWriter(fs);
        w.Write("RIFF"u8.ToArray());
        w.Write(36 + dataBytes);
        w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray());
        w.Write(16);
        w.Write((short)1);
        w.Write((short)2);
        w.Write(44100);
        w.Write(44100 * 4);
        w.Write((short)4);
        w.Write((short)16);
        w.Write("data"u8.ToArray());
        w.Write(dataBytes);
        w.Write(new byte[dataBytes]);
        return path;
    }

    private string[] Debris() => Directory.GetFiles(_dir, "*.orgztmp");

    [Fact]
    public void A_completed_change_replaces_the_file()
    {
        var path = MakeFile("a.bin", "before");

        Assert.True(AtomicFile.MutateCopy(path, temp =>
        {
            File.WriteAllText(temp, "after");
            return true;
        }));

        Assert.Equal("after", File.ReadAllText(path));
        Assert.Empty(Debris());
    }

    [Fact]
    public void The_original_is_untouched_while_the_change_is_being_made()
    {
        var path = MakeFile("a.bin", "before");
        string? seenDuring = null;

        AtomicFile.MutateCopy(path, temp =>
        {
            File.WriteAllText(temp, "half writ");
            seenDuring = File.ReadAllText(path);
            return true;
        });

        Assert.Equal("before", seenDuring);
    }

    [Fact]
    public void A_change_that_fails_leaves_the_original_whole_and_no_debris()
    {
        var path = MakeFile("a.bin", "before");

        Assert.Throws<InvalidOperationException>(() => AtomicFile.MutateCopy(path, temp =>
        {
            File.WriteAllText(temp, "half writ");
            throw new InvalidOperationException("power cut");
        }));

        Assert.Equal("before", File.ReadAllText(path));
        Assert.Empty(Debris());
    }

    [Fact]
    public void A_change_that_finds_nothing_to_do_leaves_the_original_exactly_as_it_was()
    {
        var path = MakeFile("a.bin", "before");
        var written = File.GetLastWriteTimeUtc(path);

        Assert.False(AtomicFile.MutateCopy(path, _ => false));

        Assert.Equal("before", File.ReadAllText(path));
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        Assert.Empty(Debris());
    }

    [Fact]
    public void The_replaced_file_keeps_the_day_it_was_created()
    {
        var path = MakeFile("a.bin", "before");
        var created = new DateTime(2019, 5, 4, 12, 0, 0, DateTimeKind.Utc);
        File.SetCreationTimeUtc(path, created);

        AtomicFile.MutateCopy(path, temp => File.WriteAllText(temp, "after"));

        // Filesystems that keep no creation time report something else entirely; only one that
        // took the value in the first place can be held to keeping it.
        if (File.GetCreationTimeUtc(path).Year == 2019)
        {
            Assert.Equal(created, File.GetCreationTimeUtc(path));
        }

        Assert.Equal("after", File.ReadAllText(path));
    }

    [Fact]
    public void A_tag_is_written_through_the_copy_and_reads_back()
    {
        var path = MakeWav();

        Assert.True(AtomicFile.MutateTags(path, file =>
        {
            file.Tag.Title = "Everlong";
            return true;
        }));

        using var read = TagLib.File.Create(path);
        Assert.Equal("Everlong", read.Tag.Title);
        Assert.Empty(Debris());
    }

    [Fact]
    public void A_tag_write_that_declines_does_not_touch_the_track()
    {
        var path = MakeWav();
        var before = File.ReadAllBytes(path);

        Assert.False(AtomicFile.MutateTags(path, _ => false));

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(Debris());
    }

    [Fact]
    public void A_file_that_is_not_audio_is_refused_and_left_whole()
    {
        var path = MakeFile("notes.wav", "this is not a RIFF file at all");

        Assert.ThrowsAny<Exception>(() => AtomicFile.MutateTags(path, file =>
        {
            file.Tag.Title = "x";
            return true;
        }));

        Assert.Equal("this is not a RIFF file at all", File.ReadAllText(path));
        Assert.Empty(Debris());
    }
}
