// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Microsoft.Data.Sqlite;
using OrgZ.Models;
using OrgZ.Services.Sharing;
using OrgZ.ViewModels;
using OrgZ.Views;

namespace OrgZ.Tests;

/// <summary>
/// A playlist's year: stated in its file as <c>#ORGZ-YEAR:</c>, kept in the library, written back on
/// every rewrite, carried over sharing, and used to order the sidebar when asked to.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public class PlaylistYearTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"orgz-plyear-{Guid.NewGuid():N}");
    private readonly string _dbPath;

    public PlaylistYearTests()
    {
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "library.db");
    }

    public void Dispose()
    {
        MediaCache.OverrideCachePath(null);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private string Touch(string relativePath)
    {
        var full = Path.GetFullPath(Path.Combine(_root, relativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, string.Empty);
        return full;
    }

    private static MediaItem Track(string path, string title) => new()
    {
        Id = path,
        Kind = MediaKind.Music,
        FilePath = path,
        Artist = "Kylie Minogue",
        Title = title,
        Duration = TimeSpan.FromSeconds(200),
    };

    // ── the directive ──

    [Theory]
    [InlineData("1988", 1988)]
    [InlineData(" 1988 ", 1988)]
    [InlineData("1988-07-04", 1988)]
    [InlineData("0042", 42)]
    [InlineData("", null)]
    [InlineData("88", null)]
    [InlineData("19880", null)]
    [InlineData("nope", null)]
    [InlineData("0000", null)]
    public void A_year_is_four_digits_or_the_start_of_a_date(string value, int? expected)
    {
        Assert.Equal(expected, PlaylistExporter.ParseYear(value));
    }

    [Fact]
    public void The_year_directive_is_read_from_the_file()
    {
        var path = Path.Combine(_root, "Kylie.m3u8");
        File.WriteAllText(path, "#EXTM3U\n#PLAYLIST:Kylie Minogue - Kylie\n#ORGZ-FOLDER:New Albums\n#ORGZ-YEAR:1988-07-04\nsong.flac\n");

        var result = PlaylistImporter.Import(path);

        Assert.Equal(1988, result.Year);
        Assert.Equal("New Albums", result.Folder);
        Assert.Single(result.TrackPaths);   // the directive is not mistaken for a track
    }

    [Fact]
    public void A_file_without_the_directive_has_no_year()
    {
        var path = Path.Combine(_root, "Mix.m3u8");
        File.WriteAllText(path, "#EXTM3U\n#PLAYLIST:Mix\nsong.flac\n");

        Assert.Null(PlaylistImporter.Import(path).Year);
    }

    [Fact]
    public void Export_then_import_keeps_the_year_and_the_folder()
    {
        var song = Touch("Kylie/01 I Should Be So Lucky.flac");
        var path = Path.Combine(_root, "Kylie.m3u8");

        PlaylistExporter.ExportM3U8(path, "Kylie Minogue - Kylie", [Track(song, "I Should Be So Lucky")], relativeTo: _root, folder: "New Albums", year: 1988);
        var result = PlaylistImporter.Import(path);

        Assert.Contains("#ORGZ-YEAR:1988", File.ReadAllText(path));
        Assert.Equal(1988, result.Year);
        Assert.Equal("New Albums", result.Folder);
        Assert.Equal([song], result.TrackPaths);
    }

    [Fact]
    public void Export_writes_no_year_line_when_there_is_none()
    {
        var path = Path.Combine(_root, "Mix.m3u8");
        PlaylistExporter.ExportM3U8(path, "Mix", [Track(Touch("a.flac"), "A")], relativeTo: _root);

        Assert.DoesNotContain(PlaylistExporter.YearDirective, File.ReadAllText(path));
    }

    // ── the library ──

    [Fact]
    public void The_library_stores_sets_and_clears_the_year()
    {
        MediaCache.OverrideCachePath(_dbPath);
        LibrarySchema.EnsureCreated();

        var dated = PlaylistStore.CreatePlaylist("Kylie", year: 1988);
        var undated = PlaylistStore.CreatePlaylist("Mix");
        Assert.Equal(1988, PlaylistStore.LoadAllPlaylists().Single(p => p.Id == dated).Year);
        Assert.Null(PlaylistStore.LoadAllPlaylists().Single(p => p.Id == undated).Year);

        PlaylistStore.SetPlaylistYear(undated, 2004);
        PlaylistStore.SetPlaylistYear(dated, null);
        Assert.Equal(2004, PlaylistStore.LoadAllPlaylists().Single(p => p.Id == undated).Year);
        Assert.Null(PlaylistStore.LoadAllPlaylists().Single(p => p.Id == dated).Year);
    }

    [Fact]
    public void A_library_from_before_years_gains_the_column_and_keeps_its_playlists()
    {
        using (var seed = new SqliteConnection($"Data Source={_dbPath}"))
        {
            seed.Open();
            using var create = seed.CreateCommand();
            create.CommandText = """
                CREATE TABLE Playlists (Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, Source TEXT NOT NULL DEFAULT 'Library',
                    CreatedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL, SourcePath TEXT NOT NULL DEFAULT '', Folder TEXT NOT NULL DEFAULT '');
                INSERT INTO Playlists (Name, CreatedAt, UpdatedAt, Folder) VALUES ('Old One', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', 'New Albums');
                """;
            create.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        MediaCache.OverrideCachePath(_dbPath);
        LibrarySchema.EnsureCreated();

        var old = Assert.Single(PlaylistStore.LoadAllPlaylists());
        Assert.Equal("Old One", old.Name);
        Assert.Equal("New Albums", old.Folder);
        Assert.Null(old.Year);

        PlaylistStore.SetPlaylistYear(old.Id, 1988);
        Assert.Equal(1988, Assert.Single(PlaylistStore.LoadAllPlaylists()).Year);
    }

    [Fact]
    public void The_year_survives_a_rewrite_of_the_file()
    {
        // Every rewrite - a reorder, a rename, a folder move - writes the file from what the library
        // holds. Anything the writer didn't pass through would be gone after the first edit.
        MediaCache.OverrideCachePath(_dbPath);
        LibrarySchema.EnsureCreated();

        var first = Touch("Kylie/01.flac");
        var second = Touch("Kylie/02.flac");
        var file = PlaylistFolderSync.PathFor(_root, "Kylie");
        File.WriteAllText(file, $"#EXTM3U\n#PLAYLIST:Kylie\n#ORGZ-YEAR:1988\n{first}\n{second}\n");

        var imported = PlaylistImporter.Import(file);
        var id = PlaylistStore.CreatePlaylist("Kylie", "M3U8", file, imported.Folder, imported.Year);
        var playlist = PlaylistStore.LoadAllPlaylists().Single(p => p.Id == id);

        // Reordered, then renamed, then moved to a folder.
        PlaylistFolderSync.WriteTo(file, _root, playlist.Name, [Track(second, "Two"), Track(first, "One")], playlist.Folder, playlist.Year);
        PlaylistFolderSync.WriteTo(file, _root, "Kylie (Remastered)", [Track(second, "Two"), Track(first, "One")], playlist.Folder, playlist.Year);
        PlaylistFolderSync.WriteTo(file, _root, "Kylie (Remastered)", [Track(second, "Two"), Track(first, "One")], "New Albums", playlist.Year);

        var after = PlaylistImporter.Import(file);
        Assert.Equal(1988, after.Year);
        Assert.Equal("New Albums", after.Folder);
        Assert.Equal("Kylie (Remastered)", after.Name);
        Assert.Equal([second, first], after.TrackPaths);
    }

    // ── sidebar order ──

    private static Playlist P(string name, int? year) => new() { Name = name, Year = year };

    [Fact]
    public void Name_order_is_left_exactly_as_the_library_gives_it()
    {
        // The library's name order is SQLite's, which is case-sensitive; name mode must not re-sort it.
        var fromLibrary = new[] { P("Kylie Minogue - Kylie", 1988), P("Kylie Minogue - Enjoy Yourself", 1989), P("kylie remixes", null) };

        Assert.Equal(fromLibrary.Select(p => p.Name), MainWindowViewModel.OrderPlaylists(fromLibrary, byYear: false).Select(p => p.Name));
    }

    [Fact]
    public void Year_order_is_oldest_first_undated_last_and_ties_by_name()
    {
        var playlists = new[]
        {
            P("Mix", null),
            P("Kylie Minogue - Enjoy Yourself", 1989),
            P("Rhythm of Love", 1990),
            P("Kylie Minogue - Kylie", 1988),
            P("Another Mix", null),
            P("Enjoy Yourself (Remixes)", 1989),
        };

        var ordered = MainWindowViewModel.OrderPlaylists(playlists, byYear: true).Select(p => p.Name).ToList();

        Assert.Equal(
        [
            "Kylie Minogue - Kylie",
            "Enjoy Yourself (Remixes)",
            "Kylie Minogue - Enjoy Yourself",
            "Rhythm of Love",
            "Another Mix",
            "Mix",
        ], ordered);
    }

    // ── sharing ──

    private static readonly DiscoveredShare Share = new("Den", "den.local", 7391, "192.168.1.50");

    [Fact]
    public void The_year_travels_over_library_sharing()
    {
        var json = LibraryShareServer.BuildPlaylistsJson(
        [
            new LibraryShareServer.ServedPlaylist("Kylie", ["a"], Folder: "New Albums", Year: 1988),
            new LibraryShareServer.ServedPlaylist("Mix", ["b"]),
        ]);

        var parsed = ShareDiscovery.ParsePlaylists(json, Share);

        Assert.Equal(1988, parsed[0].Year);
        Assert.Equal("New Albums", parsed[0].Folder);
        Assert.Null(parsed[1].Year);
    }

    [Fact]
    public void A_server_that_predates_years_still_parses()
    {
        const string legacy = """{"playlists":[{"name":"Old","trackIds":["x"],"type":"playlist","folder":"A"}]}""";

        var only = Assert.Single(ShareDiscovery.ParsePlaylists(legacy, Share));
        Assert.Null(only.Year);
        Assert.Equal("A", only.Folder);
    }

    // ── Get Info ──

    [Theory]
    [InlineData("", true, null)]
    [InlineData("   ", true, null)]
    [InlineData("1988", true, 1988)]
    [InlineData("1988-07-04", true, 1988)]
    [InlineData("88", false, null)]
    [InlineData("soon", false, null)]
    public void Get_Info_takes_a_year_a_date_or_nothing(string text, bool accepted, int? year)
    {
        Assert.Equal(accepted, PlaylistInfoDialog.TryReadYear(text, out var read));
        Assert.Equal(year, read);
    }
}
