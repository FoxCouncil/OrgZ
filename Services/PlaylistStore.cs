// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Microsoft.Data.Sqlite;

namespace OrgZ.Services;

/// <summary>
/// Playlists and their track order in the library database.
/// </summary>
public static class PlaylistStore
{
    private static string ConnectionString => LibraryDb.ConnectionString;

    public static int CreatePlaylist(string name, string source = "Library", string sourcePath = "", string folder = "", int? year = null)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        var now = DateTime.UtcNow.ToString("o");
        cmd.CommandText = "INSERT INTO Playlists (Name, Source, SourcePath, Folder, Year, CreatedAt, UpdatedAt) VALUES (@name, @source, @path, @folder, @year, @now, @now); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@folder", folder ?? string.Empty);
        cmd.Parameters.AddWithValue("@year", year is { } y ? y : DBNull.Value);
        cmd.Parameters.AddWithValue("@source", string.IsNullOrWhiteSpace(source) ? "Library" : source);
        cmd.Parameters.AddWithValue("@path", sourcePath ?? string.Empty);
        cmd.Parameters.AddWithValue("@now", now);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>Replaces a playlist's tracks wholesale; used when the file on disk is authoritative.</summary>
    public static void ReplacePlaylistTracks(int playlistId, IEnumerable<string> mediaIds)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var tx = connection.BeginTransaction();

        // Every command must carry the transaction: Microsoft.Data.Sqlite throws when a
        // connection has a pending transaction and the command's is null.
        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM PlaylistTracks WHERE PlaylistId = @pid";
            clear.Parameters.AddWithValue("@pid", playlistId);
            clear.ExecuteNonQuery();
        }

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = tx;
            // AddedAt is NOT NULL with no default, and OR IGNORE swallows the constraint
            // violation - omitting it inserts nothing, silently.
            insert.CommandText = "INSERT OR IGNORE INTO PlaylistTracks (PlaylistId, MediaId, SortOrder, AddedAt) VALUES (@pid, @mid, @order, @now)";
            var pid = insert.Parameters.Add("@pid", SqliteType.Integer);
            var mid = insert.Parameters.Add("@mid", SqliteType.Text);
            var ord = insert.Parameters.Add("@order", SqliteType.Integer);
            insert.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
            pid.Value = playlistId;

            var order = 0;
            foreach (var mediaId in mediaIds)
            {
                mid.Value = mediaId;
                ord.Value = order++;
                insert.ExecuteNonQuery();
            }
        }

        using (var touch = connection.CreateCommand())
        {
            touch.Transaction = tx;
            touch.CommandText = "UPDATE Playlists SET UpdatedAt = @now WHERE Id = @pid";
            touch.Parameters.AddWithValue("@pid", playlistId);
            touch.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
            touch.ExecuteNonQuery();
        }

        tx.Commit();
    }

    /// <summary>
    /// Records the file a playlist is backed by, and marks it as file-backed. Every local
    /// playlist ends up here once written, so discovery matches it instead of creating a
    /// second row for the same file.
    /// </summary>
    public static void SetPlaylistSourcePath(int id, string sourcePath)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Playlists SET SourcePath = @path, Source = @source WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@path", sourcePath ?? string.Empty);
        cmd.Parameters.AddWithValue("@source", "M3U8");
        cmd.ExecuteNonQuery();
    }

    /// <summary>Moves a playlist to a virtual folder; empty puts it back at the root.</summary>
    public static void SetPlaylistFolder(int id, string folder)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Playlists SET Folder = @folder, UpdatedAt = @now WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@folder", folder ?? string.Empty);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Sets or clears (null) a playlist's stated year.</summary>
    public static void SetPlaylistYear(int id, int? year)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Playlists SET Year = @year, UpdatedAt = @now WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@year", year is { } y ? y : DBNull.Value);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Returns a playlist's <c>Source</c> ("Library", "M3U8", ...), or "Library" if unknown.</summary>
    public static string GetPlaylistSource(int id)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Source FROM Playlists WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        return cmd.ExecuteScalar() is string s && !string.IsNullOrWhiteSpace(s) ? s : "Library";
    }

    public static void RenamePlaylist(int id, string newName)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Playlists SET Name = @name, UpdatedAt = @now WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@name", newName);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public static void DeletePlaylist(int id)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        // Enable foreign keys for CASCADE
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            pragma.ExecuteNonQuery();
        }

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM Playlists WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    public static List<Playlist> LoadAllPlaylists()
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Id, Name, Source, CreatedAt, UpdatedAt, SourcePath, Folder, Year FROM Playlists ORDER BY Name";

        var playlists = new List<Playlist>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            playlists.Add(new Playlist
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                Source = reader.IsDBNull(2) ? "Library" : reader.GetString(2),
                CreatedAt = DateTime.Parse(reader.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind),
                UpdatedAt = DateTime.Parse(reader.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind),
                SourcePath = reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                Folder = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                Year = reader.IsDBNull(7) ? null : reader.GetInt32(7),
            });
        }

        return playlists;
    }

    public static void AddTrackToPlaylist(int playlistId, string mediaId)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        // Get next sort order
        using var countCmd = connection.CreateCommand();
        countCmd.CommandText = "SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM PlaylistTracks WHERE PlaylistId = @pid";
        countCmd.Parameters.AddWithValue("@pid", playlistId);
        var nextSort = Convert.ToInt32(countCmd.ExecuteScalar());

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO PlaylistTracks (PlaylistId, MediaId, SortOrder, AddedAt) VALUES (@pid, @mid, @sort, @now)";
        cmd.Parameters.AddWithValue("@pid", playlistId);
        cmd.Parameters.AddWithValue("@mid", mediaId);
        cmd.Parameters.AddWithValue("@sort", nextSort);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();

        // Update playlist timestamp
        using var upd = connection.CreateCommand();
        upd.CommandText = "UPDATE Playlists SET UpdatedAt = @now WHERE Id = @pid";
        upd.Parameters.AddWithValue("@pid", playlistId);
        upd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        upd.ExecuteNonQuery();
    }

    public static void RemoveTrackFromPlaylist(int playlistId, string mediaId)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM PlaylistTracks WHERE PlaylistId = @pid AND MediaId = @mid";
        cmd.Parameters.AddWithValue("@pid", playlistId);
        cmd.Parameters.AddWithValue("@mid", mediaId);
        cmd.ExecuteNonQuery();
    }

    public static List<string> GetPlaylistTrackIds(int playlistId)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT MediaId FROM PlaylistTracks WHERE PlaylistId = @pid ORDER BY SortOrder";
        cmd.Parameters.AddWithValue("@pid", playlistId);

        var ids = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    public static void ReorderPlaylistTracks(int playlistId, List<string> orderedMediaIds)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using var tx = connection.BeginTransaction();

        for (int i = 0; i < orderedMediaIds.Count; i++)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE PlaylistTracks SET SortOrder = @sort WHERE PlaylistId = @pid AND MediaId = @mid";
            cmd.Parameters.AddWithValue("@sort", i);
            cmd.Parameters.AddWithValue("@pid", playlistId);
            cmd.Parameters.AddWithValue("@mid", orderedMediaIds[i]);
            cmd.ExecuteNonQuery();
        }

        using var upd = connection.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE Playlists SET UpdatedAt = @now WHERE Id = @pid";
        upd.Parameters.AddWithValue("@pid", playlistId);
        upd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        upd.ExecuteNonQuery();

        tx.Commit();
    }
}
