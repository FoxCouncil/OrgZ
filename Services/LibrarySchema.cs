// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Microsoft.Data.Sqlite;
using Serilog;

namespace OrgZ.Services;

/// <summary>
/// The tables of the library database: created when missing, and brought up to the current
/// shape when the file comes from an older version.
/// </summary>
public static class LibrarySchema
{
    private static readonly ILogger _log = Logging.For("LibrarySchema");

    private static string ConnectionString => LibraryDb.ConnectionString;

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(LibraryDb.Directory);

        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS Media (
                    Id                      TEXT PRIMARY KEY,
                    Kind                    TEXT NOT NULL,

                    Title                   TEXT,
                    Artist                  TEXT,
                    Album                   TEXT,
                    Duration                INTEGER,
                    IsFavorite              INTEGER NOT NULL DEFAULT 0,
                    LastPlayed              TEXT,
                    DateAdded               TEXT NOT NULL,

                    FilePath                TEXT,
                    FileName                TEXT,
                    Extension               TEXT,
                    FileSize                INTEGER,
                    LastModified            TEXT,
                    Year                    INTEGER,
                    Track                   INTEGER,
                    TotalTracks             INTEGER,
                    Disc                    INTEGER,
                    TotalDiscs              INTEGER,
                    HasAlbumArt             INTEGER,
                    FileNameMatchesHeaders  INTEGER,
                    MimeType                TEXT,
                    Genre                   TEXT,
                    Composer                TEXT,
                    Comment                 TEXT,
                    BPM                     INTEGER,
                    AudioBitrate            INTEGER,
                    SampleRate              INTEGER,
                    BitDepth                INTEGER,
                    AudioChannels           INTEGER,
                    EncoderSettings         TEXT,
                    CodecDescription        TEXT,
                    Issues                  TEXT,

                    StreamUrl               TEXT,
                    Source                   TEXT,
                    SourceId                TEXT,
                    HomepageUrl             TEXT,
                    FaviconUrl              TEXT,
                    Country                 TEXT,
                    CountryCode             TEXT,
                    Tags                    TEXT,
                    Codec                   TEXT,
                    Bitrate                 INTEGER,
                    Votes                   INTEGER,
                    ClickCount              INTEGER,
                    IsHls                   INTEGER NOT NULL DEFAULT 0,

                    Rating                  INTEGER,
                    PlayCount               INTEGER NOT NULL DEFAULT 0,
                    IsIgnored               INTEGER NOT NULL DEFAULT 0,

                    VolumeAdjustment        INTEGER NOT NULL DEFAULT 0,
                    EqPreset                TEXT,
                    StartTime               INTEGER,
                    StopTime                INTEGER,
                    UseStartTime            INTEGER NOT NULL DEFAULT 0,
                    UseStopTime             INTEGER NOT NULL DEFAULT 0,

                    DiscId                  TEXT,
                    LastPositionMs          INTEGER NOT NULL DEFAULT 0,
                    ReplayGainTrackGain     REAL
                )
                """;
            cmd.ExecuteNonQuery();
        }

        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                CREATE INDEX IF NOT EXISTS IX_Media_Kind ON Media(Kind);
                CREATE INDEX IF NOT EXISTS IX_Media_Kind_Source ON Media(Kind, Source);
                CREATE INDEX IF NOT EXISTS IX_Media_Title ON Media(Title);
                CREATE INDEX IF NOT EXISTS IX_Media_Artist ON Media(Artist);
                """;
            cmd.ExecuteNonQuery();
        }


        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS Playlists (
                    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name        TEXT NOT NULL,
                    Source      TEXT NOT NULL DEFAULT 'Library',
                    CreatedAt   TEXT NOT NULL,
                    UpdatedAt   TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS PlaylistTracks (
                    PlaylistId  INTEGER NOT NULL,
                    MediaId     TEXT NOT NULL,
                    SortOrder   INTEGER NOT NULL,
                    AddedAt     TEXT NOT NULL,
                    PRIMARY KEY (PlaylistId, MediaId),
                    FOREIGN KEY (PlaylistId) REFERENCES Playlists(Id) ON DELETE CASCADE,
                    FOREIGN KEY (MediaId) REFERENCES Media(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS IX_PlaylistTracks_PlaylistId ON PlaylistTracks(PlaylistId);

                CREATE TABLE IF NOT EXISTS CdMetadataCache (
                    DiscId      TEXT PRIMARY KEY,
                    ReleaseMbid TEXT,
                    Artist      TEXT,
                    Album       TEXT,
                    Year        INTEGER,
                    TracksJson  TEXT,
                    CoverArt    BLOB,
                    Genre       TEXT,
                    CachedAt    TEXT NOT NULL
                );

                -- User state for BUNDLED radio stations. The catalogue itself reloads fresh
                -- from the embedded JSON every launch (never persisted; the startup purge
                -- deletes any stray non-user radio rows), so favorites / play counts /
                -- renames live here, keyed by the station's stable catalogue id, and are
                -- re-applied over the freshly loaded list. User-added stations ('user'
                -- Source) keep their real Media rows and never touch this table.
                CREATE TABLE IF NOT EXISTS RadioState (
                    Id            TEXT PRIMARY KEY,
                    IsFavorite    INTEGER NOT NULL DEFAULT 0,
                    PlayCount     INTEGER NOT NULL DEFAULT 0,
                    LastPlayed    TEXT,
                    TitleOverride TEXT
                );

                """;
            cmd.ExecuteNonQuery();
        }

        MigrateOldTables(connection);
        MigrateAddColumns(connection);
        MigrateAddCdCacheColumns(connection);
        MigrateAddPlaylistColumns(connection);
        PurgeOrphanedPlaylistTracks(connection);
        MergeCaseOnlyDuplicates(connection);
    }

    /// <summary>
    /// Merges rows whose file paths differ only in case. A track's id is its path, and SQLite
    /// compares text exactly, so renaming a folder from "The Colour And The Shape" to
    /// "The Colour and the Shape" - which Windows treats as the same folder - left every track in
    /// it with two rows. Anything that then keyed tracks by path case-insensitively hit a
    /// collision and threw on startup.
    ///
    /// The survivor is the most recently added row: a scan writes the path exactly as it reads it
    /// off disk, so the newest row carries the casing the folder has now. (Asking the filesystem
    /// which one exists is no help - on Windows both do.) The others hand over their playlist
    /// places and go. Cheap when there is nothing to do, which is the normal case.
    ///
    /// Only rows that name ONE file are merged. On a case-sensitive volume (Linux, some macOS
    /// and NAS volumes) "Foo.mp3" and "foo.mp3" are two files that can sit side by side, and
    /// merging them deleted a real track's row - with its plays and rating - at every start.
    /// <see cref="Helpers.CaseTwins"/> reads the answer from the folder.
    /// </summary>
    internal static void MergeCaseOnlyDuplicates(SqliteConnection connection) => MergeCaseOnlyDuplicates(connection, Helpers.CaseTwins.AreOneFile);

    /// <inheritdoc cref="MergeCaseOnlyDuplicates(SqliteConnection)"/>
    internal static void MergeCaseOnlyDuplicates(SqliteConnection connection, Func<string, string, bool> areOneFile)
    {
        var groups = new Dictionary<string, List<(string Id, string Path)>>(StringComparer.Ordinal);
        using (var find = connection.CreateCommand())
        {
            find.CommandText = """
                SELECT Id, FilePath FROM Media
                WHERE FilePath IS NOT NULL AND FilePath <> ''
                  AND LOWER(FilePath) IN (
                      SELECT LOWER(FilePath) FROM Media
                      WHERE FilePath IS NOT NULL AND FilePath <> ''
                      GROUP BY LOWER(FilePath) HAVING COUNT(*) > 1)
                ORDER BY DateAdded
                """;
            using var reader = find.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.GetString(1).ToLowerInvariant();
                if (!groups.TryGetValue(key, out var ids))
                {
                    groups[key] = ids = [];
                }
                ids.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        if (groups.Count == 0)
        {
            return;
        }

        using var transaction = connection.BeginTransaction();
        int merged = 0;
        foreach (var (_, ids) in groups)
        {
            var (keep, keepPath) = ids[^1];   // ordered by DateAdded, so this is the newest
            foreach (var (drop, dropPath) in ids.Where(row => !string.Equals(row.Id, keep, StringComparison.Ordinal)))
            {
                if (!areOneFile(dropPath, keepPath))
                {
                    continue;   // two real files whose names differ only in case
                }

                using (var move = connection.CreateCommand())
                {
                    // The kept row may already be in the same playlist, so the move is OR IGNORE
                    // and whatever is left over is deleted with the row.
                    move.CommandText = "UPDATE OR IGNORE PlaylistTracks SET MediaId = @keep WHERE MediaId = @drop";
                    move.Parameters.AddWithValue("@keep", keep);
                    move.Parameters.AddWithValue("@drop", drop);
                    move.ExecuteNonQuery();
                }
                using (var del = connection.CreateCommand())
                {
                    del.CommandText = "DELETE FROM PlaylistTracks WHERE MediaId = @drop; DELETE FROM Media WHERE Id = @drop";
                    del.Parameters.AddWithValue("@drop", drop);
                    del.ExecuteNonQuery();
                }
                merged++;
            }
        }
        transaction.Commit();

        if (merged > 0)
        {
            _log.Information("Merged {Count} duplicate track row(s) whose paths differed only in case", merged);
        }
    }

    /// <summary>
    /// PlaylistTracks declares ON DELETE CASCADE, but SQLite only
    /// honors it when <c>PRAGMA foreign_keys</c> is on for the deleting connection - which it
    /// historically wasn't, so every RemoveLibraryFiles left ghost membership rows behind
    /// forever. The delete paths now clean up in-transaction; this sweeps the ghosts already
    /// accumulated (and any a future path forgets). Cheap: the table is small and the subquery
    /// hits Media's primary key.
    /// </summary>
    private static void PurgeOrphanedPlaylistTracks(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM PlaylistTracks WHERE MediaId NOT IN (SELECT Id FROM Media)";
        var purged = cmd.ExecuteNonQuery();
        if (purged > 0)
        {
            _log.Information("Purged {Count} orphaned playlist membership row(s)", purged);
        }
    }

    /// <summary>
    /// Idempotent column additions for the <c>Playlists</c> table. Existing rows pick up
    /// the default 'Library' source.
    /// </summary>
    private static void MigrateAddPlaylistColumns(SqliteConnection connection)
    {
        var columns = new[]
        {
            "Source TEXT NOT NULL DEFAULT 'Library'",
            // Discovery key: matched on rescan so a file updates its playlist rather than duplicating it.
            "SourcePath TEXT NOT NULL DEFAULT ''",
            // Virtual sidebar folder ("A" or "A/B"); the .m3u8 itself stays flat in the music root.
            "Folder TEXT NOT NULL DEFAULT ''",
            // Stated year from the file's #ORGZ-YEAR directive; NULL when it has none.
            "Year INTEGER",
        };

        AddMissingColumns(connection, "Playlists", columns);
    }

    private static void MigrateOldTables(SqliteConnection connection)
    {
        var hasAudioFiles = TableExists(connection, "AudioFiles");
        var hasRadioStations = TableExists(connection, "RadioStations");

        if (!hasAudioFiles && !hasRadioStations)
        {
            return;
        }

        using var transaction = connection.BeginTransaction();

        if (hasAudioFiles)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO Media
                    (Id, Kind, Title, Artist, Album, Duration, DateAdded,
                     FilePath, FileName, Extension, FileSize, LastModified,
                     Year, Track, TotalTracks, Disc, TotalDiscs,
                     HasAlbumArt, FileNameMatchesHeaders, MimeType, Issues)
                SELECT
                    FilePath, 'Music', Title, Artist, Album, Duration, COALESCE(LastModified, datetime('now')),
                    FilePath, FileName, Extension, FileSize, LastModified,
                    Year, Track, TotalTracks, Disc, TotalDiscs,
                    HasAlbumArt, FileNameMatchesHeaders, MimeType, Issues
                FROM AudioFiles
                """;
            cmd.ExecuteNonQuery();

            using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TABLE AudioFiles";
            drop.ExecuteNonQuery();
        }

        if (hasRadioStations)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO Media
                    (Id, Kind, Title, DateAdded, IsFavorite, LastPlayed,
                     StreamUrl, Source, SourceId, HomepageUrl, FaviconUrl,
                     Country, CountryCode, Tags, Codec, Bitrate,
                     Votes, ClickCount, IsHls)
                SELECT
                    CASE
                        WHEN Source = 'radiobrowser' THEN 'rb:' || SourceId
                        ELSE 'user:' || Id
                    END,
                    'Radio', Name, DateAdded, IsFavorite, LastPlayed,
                    StreamUrl, Source, SourceId, HomepageUrl, FaviconUrl,
                    Country, CountryCode, Tags, Codec, Bitrate,
                    Votes, ClickCount, IsHls
                FROM RadioStations
                """;
            cmd.ExecuteNonQuery();

            using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TABLE RadioStations";
            drop.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>The column names a table actually has, per PRAGMA table_info.</summary>
    private static HashSet<string> ExistingColumns(SqliteConnection connection, string table)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            names.Add(reader.GetString(1));
        }
        return names;
    }

    /// <summary>
    /// Adds only the columns a table is actually missing. The old shape - attempt every
    /// historical ALTER and swallow the SqliteException - also swallowed real failures
    /// (locked file, read-only db, corruption), which then surfaced as a crash deep in
    /// ReadMediaItem instead of a clear one here.
    /// </summary>
    private static void AddMissingColumns(SqliteConnection connection, string table, string[] columns)
    {
        var existing = ExistingColumns(connection, table);
        foreach (var col in columns)
        {
            var name = col[..col.IndexOf(' ')];
            if (existing.Contains(name))
            {
                continue;
            }

            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {col}";
            cmd.ExecuteNonQuery();
        }
    }

    private static void MigrateAddColumns(SqliteConnection connection)
    {
        var columns = new[]
        {
            "Rating INTEGER",
            "PlayCount INTEGER NOT NULL DEFAULT 0",
            "Genre TEXT",
            "Composer TEXT",
            "Comment TEXT",
            "BPM INTEGER",
            "AudioBitrate INTEGER",
            "SampleRate INTEGER",
            "BitDepth INTEGER",
            "AudioChannels INTEGER",
            "EncoderSettings TEXT",
            "CodecDescription TEXT",
            "VolumeAdjustment INTEGER NOT NULL DEFAULT 0",
            "EqPreset TEXT",
            "StartTime INTEGER",
            "StopTime INTEGER",
            "UseStartTime INTEGER NOT NULL DEFAULT 0",
            "UseStopTime INTEGER NOT NULL DEFAULT 0",
            "IsIgnored INTEGER NOT NULL DEFAULT 0",
            "DiscId TEXT",
            "LastPositionMs INTEGER NOT NULL DEFAULT 0",
            "ReplayGainTrackGain REAL",
        };

        AddMissingColumns(connection, "Media", columns);
    }

    /// <summary>
    /// Idempotent column additions for the <c>CdMetadataCache</c> table.
    /// New fields land here so older rows pick up nulls and get backfilled on
    /// the next disc scan (CdAudioService treats null Genre as "go re-fetch").
    /// </summary>
    private static void MigrateAddCdCacheColumns(SqliteConnection connection)
    {
        var columns = new[]
        {
            "Genre TEXT",
            // 0 = pre-versioned row: re-fetches once, then records the version it settled at.
            "LookupVersion INTEGER NOT NULL DEFAULT 0",
        };

        AddMissingColumns(connection, "CdMetadataCache", columns);
    }

    private static bool TableExists(SqliteConnection connection, string tableName)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@Name";
        cmd.Parameters.AddWithValue("@Name", tableName);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }
}
