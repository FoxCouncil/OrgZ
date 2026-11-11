// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// A track whose artwork fails part-way has its thumbnails taken back off the .ithmb files.
/// During a sync the next track's thumbnail offset comes from the batch's record of each file's
/// length, not from the file. That record stayed ahead of the trimmed file, so every later cover
/// in the sync was recorded at an offset past where its bytes really were.
/// </summary>
public sealed class ArtworkRollbackTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("orgz-artroll-").FullName;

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

    private string Ithmb(string name, int bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    private static void Append(string path, int bytes)
    {
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write);
        fs.Write(new byte[bytes]);
    }

    private IPodTrackImporter.BinaryBatch Batch() => new(_dir, "Video 5.5G", "000A2700DEADBEEF");

    [Fact]
    public void After_a_failed_track_the_next_offset_is_where_the_next_append_lands()
    {
        var small = Ithmb("F1028_1.ithmb", 100);
        var large = Ithmb("F1029_1.ithmb", 500);
        var batch = Batch();

        // Track A: both thumbnails land.
        long aSmall = batch.IthmbEnd(small);
        Append(small, 40);
        batch.AdvanceIthmb(small, 40);
        long aLarge = batch.IthmbEnd(large);
        Append(large, 200);
        batch.AdvanceIthmb(large, 200);
        Assert.Equal((100, 500), (aSmall, aLarge));

        // Track B: the small thumbnail lands, the large one fails after its write.
        var appended = new List<(string Path, long Offset)> { (small, batch.IthmbEnd(small)) };
        Append(small, 40);
        batch.AdvanceIthmb(small, 40);
        appended.Add((large, batch.IthmbEnd(large)));
        Append(large, 200);
        batch.AdvanceIthmb(large, 200);

        IPodTrackImporter.RollBackThumbnailAppends(appended, batch);

        // Track A's bytes stay; track B's are gone; the record agrees with the files.
        Assert.Equal(140, new FileInfo(small).Length);
        Assert.Equal(700, new FileInfo(large).Length);
        Assert.Equal(140, batch.IthmbEnd(small));
        Assert.Equal(700, batch.IthmbEnd(large));
    }

    [Fact]
    public void A_write_that_failed_part_way_is_trimmed_too()
    {
        var small = Ithmb("F1028_1.ithmb", 100);
        var batch = Batch();

        // The offset is recorded before the write; the write then dies after 7 of its bytes.
        var appended = new List<(string Path, long Offset)> { (small, batch.IthmbEnd(small)) };
        Append(small, 7);

        IPodTrackImporter.RollBackThumbnailAppends(appended, batch);

        Assert.Equal(100, new FileInfo(small).Length);
        Assert.Equal(100, batch.IthmbEnd(small));
    }

    [Fact]
    public void A_file_the_failed_track_created_ends_empty()
    {
        var rolled = Path.Combine(_dir, "F1028_2.ithmb");
        var batch = Batch();

        var appended = new List<(string Path, long Offset)> { (rolled, batch.IthmbEnd(rolled)) };
        Append(rolled, 64);
        batch.AdvanceIthmb(rolled, 64);

        IPodTrackImporter.RollBackThumbnailAppends(appended, batch);

        Assert.Equal(0, new FileInfo(rolled).Length);
        Assert.Equal(0, batch.IthmbEnd(rolled));
    }

    [Fact]
    public void A_file_that_was_never_created_is_not_an_error()
    {
        var never = Path.Combine(_dir, "F1028_3.ithmb");
        var batch = Batch();
        var appended = new List<(string Path, long Offset)> { (never, batch.IthmbEnd(never)) };

        IPodTrackImporter.RollBackThumbnailAppends(appended, batch);

        Assert.False(File.Exists(never));
        Assert.Equal(0, batch.IthmbEnd(never));
    }

    [Fact]
    public void Outside_a_sync_the_files_are_trimmed()
    {
        var small = Ithmb("F1028_1.ithmb", 100);
        var appended = new List<(string Path, long Offset)> { (small, 100) };
        Append(small, 40);

        IPodTrackImporter.RollBackThumbnailAppends(appended, batch: null);

        Assert.Equal(100, new FileInfo(small).Length);
    }

    [Fact]
    public void Two_thumbnails_in_one_file_roll_back_to_the_first_offset()
    {
        var small = Ithmb("F1028_1.ithmb", 100);
        var batch = Batch();

        var appended = new List<(string Path, long Offset)> { (small, batch.IthmbEnd(small)) };
        Append(small, 40);
        batch.AdvanceIthmb(small, 40);
        appended.Add((small, batch.IthmbEnd(small)));
        Append(small, 40);
        batch.AdvanceIthmb(small, 40);

        IPodTrackImporter.RollBackThumbnailAppends(appended, batch);

        Assert.Equal(100, new FileInfo(small).Length);
        Assert.Equal(100, batch.IthmbEnd(small));
    }
}
