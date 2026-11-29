// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Microsoft.Data.Sqlite;
using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// A case-only folder rename ("The Colour And The Shape" to "The Colour and the Shape") used to
/// leave every track in it with two rows, because a track's id is its path and SQLite compares
/// text exactly. Anything that keyed tracks by path case-insensitively then threw on startup.
/// Opening the library merges those rows.
/// </summary>
public class MediaCacheCaseDuplicateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"orgz-dupe-{Guid.NewGuid():N}");
    private readonly string? _previous;

    public MediaCacheCaseDuplicateTests()
    {
        Directory.CreateDirectory(_dir);
        _previous = Environment.GetEnvironmentVariable("ORGZ_DATA_DIR");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("ORGZ_DATA_DIR", _previous);

        // The pool keeps library.db open after the last connection is disposed, and a folder
        // holding an open file cannot be removed: every run used to leave its folder behind.
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>The file both rows describe. Windows resolves either casing to it, which is why
    /// the merge picks by age rather than by asking the filesystem.</summary>
    private string RealFile(string relative)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "audio");
        return path;
    }

    [Fact]
    public void The_newest_row_survives_and_keeps_its_playlist_place()
    {
        var real = RealFile(Path.Combine("Foo Fighters", "The Colour and the Shape", "11 - Everlong.flac"));
        var stale = real.Replace("and the Shape", "And The Shape", StringComparison.Ordinal);
        Assert.NotEqual(real, stale);

        var dbPath = Path.Combine(_dir, "library.db");
        using (var seed = new SqliteConnection($"Data Source={dbPath}"))
        {
            seed.Open();
            using var create = seed.CreateCommand();
            create.CommandText = """
                CREATE TABLE Media (Id TEXT PRIMARY KEY, Kind TEXT NOT NULL, FilePath TEXT, DateAdded TEXT NOT NULL);
                CREATE TABLE PlaylistTracks (PlaylistId INTEGER NOT NULL, MediaId TEXT NOT NULL, SortOrder INTEGER NOT NULL, AddedAt TEXT NOT NULL, PRIMARY KEY (PlaylistId, MediaId));
                """;
            create.ExecuteNonQuery();

            foreach (var (id, added) in new[] { (stale, "2026-01-01T00:00:00Z"), (real, "2026-02-01T00:00:00Z") })
            {
                using var insert = seed.CreateCommand();
                insert.CommandText = "INSERT INTO Media (Id, Kind, FilePath, DateAdded) VALUES (@id, 'Music', @id, @added)";
                insert.Parameters.AddWithValue("@id", id);
                insert.Parameters.AddWithValue("@added", added);
                insert.ExecuteNonQuery();
            }

            // The stale row is the one the playlist points at - the merge has to carry that over.
            using var place = seed.CreateCommand();
            place.CommandText = "INSERT INTO PlaylistTracks (PlaylistId, MediaId, SortOrder, AddedAt) VALUES (1, @id, 0, '2026-01-01T00:00:00Z')";
            place.Parameters.AddWithValue("@id", stale);
            place.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        using (var open = new SqliteConnection($"Data Source={dbPath}"))
        {
            open.Open();
            LibrarySchema.MergeCaseOnlyDuplicates(open);
        }
        SqliteConnection.ClearAllPools();

        using var check = new SqliteConnection($"Data Source={dbPath}");
        check.Open();
        using var read = check.CreateCommand();
        read.CommandText = "SELECT Id FROM Media";
        var ids = new List<string>();
        using (var r = read.ExecuteReader())
        {
            while (r.Read()) { ids.Add(r.GetString(0)); }
        }
        Assert.Equal([real], ids);   // the newest, which carries the casing the folder has now

        using var playlist = check.CreateCommand();
        playlist.CommandText = "SELECT MediaId FROM PlaylistTracks";
        Assert.Equal(real, playlist.ExecuteScalar() as string);
    }

    /// <summary>
    /// On a case-sensitive volume "Foo.mp3" and "foo.mp3" are two files. Merging their rows
    /// deleted a real track - its plays, its rating, its playlist place - at every start.
    /// </summary>
    [Fact]
    public void Two_real_files_whose_names_differ_only_in_case_are_both_kept()
    {
        var upper = Path.Combine(_dir, "Foo.mp3");
        var lower = Path.Combine(_dir, "foo.mp3");

        var dbPath = Path.Combine(_dir, "library.db");
        using (var seed = new SqliteConnection($"Data Source={dbPath}"))
        {
            seed.Open();
            using var create = seed.CreateCommand();
            create.CommandText = """
                CREATE TABLE Media (Id TEXT PRIMARY KEY, Kind TEXT NOT NULL, FilePath TEXT, DateAdded TEXT NOT NULL);
                CREATE TABLE PlaylistTracks (PlaylistId INTEGER NOT NULL, MediaId TEXT NOT NULL, SortOrder INTEGER NOT NULL, AddedAt TEXT NOT NULL, PRIMARY KEY (PlaylistId, MediaId));
                """;
            create.ExecuteNonQuery();

            foreach (var (id, added) in new[] { (upper, "2026-01-01T00:00:00Z"), (lower, "2026-02-01T00:00:00Z") })
            {
                using var insert = seed.CreateCommand();
                insert.CommandText = "INSERT INTO Media (Id, Kind, FilePath, DateAdded) VALUES (@id, 'Music', @id, @added)";
                insert.Parameters.AddWithValue("@id", id);
                insert.Parameters.AddWithValue("@added", added);
                insert.ExecuteNonQuery();
            }

            using var place = seed.CreateCommand();
            place.CommandText = "INSERT INTO PlaylistTracks (PlaylistId, MediaId, SortOrder, AddedAt) VALUES (1, @id, 0, '2026-01-01T00:00:00Z')";
            place.Parameters.AddWithValue("@id", upper);
            place.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        using (var open = new SqliteConnection($"Data Source={dbPath}"))
        {
            open.Open();

            // The volume says they are two files.
            LibrarySchema.MergeCaseOnlyDuplicates(open, (_, _) => false);
        }
        SqliteConnection.ClearAllPools();

        using var check = new SqliteConnection($"Data Source={dbPath}");
        check.Open();
        using var read = check.CreateCommand();
        read.CommandText = "SELECT Id FROM Media ORDER BY DateAdded";
        var ids = new List<string>();
        using (var r = read.ExecuteReader())
        {
            while (r.Read())
            {
                ids.Add(r.GetString(0));
            }
        }
        Assert.Equal([upper, lower], ids);

        using var playlist = check.CreateCommand();
        playlist.CommandText = "SELECT MediaId FROM PlaylistTracks";
        Assert.Equal(upper, playlist.ExecuteScalar() as string);
    }
}
