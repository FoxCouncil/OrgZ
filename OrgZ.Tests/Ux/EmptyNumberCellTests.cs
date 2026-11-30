// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// A file with no year in its tags has no year. Its row in the grid shows an empty Year
/// cell, as a row with no artist shows an empty Artist cell: not the number 0. Each test
/// scans a real audio file with the app's own scanner and reads the row the real window draws.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class EmptyNumberCellTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    /// <summary>A real WAV with the given tags, scanned as the library scans a file.</summary>
    private MediaItem ScannedTrack(string name, Action<TagLib.Tag>? tag = null)
    {
        var path = Path.Combine(_session.Root, "library", name + ".wav");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        const int dataBytes = 64;
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
        using (var w = new BinaryWriter(fs))
        {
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
        }

        using (var file = TagLib.File.Create(path))
        {
            file.Tag.Title = name;
            tag?.Invoke(file.Tag);
            file.Save();
        }

        var track = new MediaItem { Id = path, Kind = MediaKind.Music, FilePath = path, FileName = name + ".wav", Extension = ".wav" };
        AudioFileAnalyzer.AnalyzeFile(track);
        return track;
    }

    /// <summary>The cells of the one row the Music view draws for a track, by column header.</summary>
    private async Task<Dictionary<string, string>> RowOfAsync(MediaItem track)
    {
        var surface = await _session.WithWindowAsync(() =>
        {
            var window = new MainWindow(screenshotMode: true);
            var vm = window.ViewModel;
            vm.SetItems([track]);
            vm.SelectedSidebarItem = vm.LibraryItems.First(i => i.ViewConfigKey == "Music");
            vm.RefreshView();
            vm.UpdateData();
            return window;
        }, window => UiSurface.Describe(window));

        var lines = surface.Split('\n').Select(line => line.Trim()).ToList();
        var header = lines.Single(line => line.StartsWith("Grid [", StringComparison.Ordinal));
        var row = lines.Single(line => line.StartsWith("Row ", StringComparison.Ordinal));

        var names = header["Grid [".Length..^1].Split(" | ");
        var cells = row["Row ".Length..].Split(" | ");
        Assert.Equal(names.Length, cells.Length);

        // Two columns have no header text (the tick and the row number); the named ones are unique.
        var byHeader = new Dictionary<string, string>();
        for (var i = 0; i < names.Length; i++)
        {
            byHeader.TryAdd(names[i], cells[i]);
        }

        return byHeader;
    }

    [Fact]
    public async Task A_file_with_a_year_shows_the_year()
    {
        var row = await RowOfAsync(ScannedTrack("Dated", tag => tag.Year = 1997));

        Assert.Equal("1997", row["Year"]);
    }

    [Fact]
    public async Task A_file_with_no_year_shows_an_empty_Year_cell()
    {
        var row = await RowOfAsync(ScannedTrack("Undated"));

        Assert.Equal("-", row["Year"]);
    }

    [Fact]
    public async Task A_file_with_no_track_number_shows_an_empty_track_cell()
    {
        var row = await RowOfAsync(ScannedTrack("Unnumbered"));

        Assert.Equal("-", row["Track #"]);
    }

    [Fact]
    public async Task A_file_with_a_track_number_shows_it_with_the_count_when_there_is_one()
    {
        var alone = await RowOfAsync(ScannedTrack("Third", tag => tag.Track = 3));
        var counted = await RowOfAsync(ScannedTrack("Third Of Twelve", tag => { tag.Track = 3; tag.TrackCount = 12; }));

        Assert.Equal("3", alone["Track #"]);
        Assert.Equal("3 of 12", counted["Track #"]);
    }

    /// <summary>
    /// A library made by an older version holds the number 0 for a file with no year. Its
    /// rows show an empty cell at the next start, with no new scan.
    /// </summary>
    [Fact]
    public async Task A_library_row_stored_with_a_zero_by_an_older_version_shows_empty_cells()
    {
        var track = ScannedTrack("Stored Long Ago");
        MediaCache.UpsertMusic(track);

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(LibraryDb.ConnectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Media SET Year = 0, Track = 0, TotalTracks = 0, Disc = 0, TotalDiscs = 0, BPM = 0 WHERE Id = @id";
            command.Parameters.AddWithValue("@id", track.Id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var loaded = MediaCache.LoadAll().Single(row => row.Id == track.Id);
        var cells = await RowOfAsync(loaded);

        Assert.Equal("-", cells["Year"]);
        Assert.Equal("-", cells["Track #"]);
        Assert.Equal((null, null, null, null, null, null), (loaded.Year, loaded.Track, loaded.TotalTracks, loaded.Disc, loaded.TotalDiscs, loaded.Bpm));
    }
}
