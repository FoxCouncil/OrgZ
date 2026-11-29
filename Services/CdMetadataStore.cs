// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Microsoft.Data.Sqlite;

namespace OrgZ.Services;

/// <summary>
/// What MusicBrainz said about a disc, kept by disc id so a disc is looked up once.
/// </summary>
public static class CdMetadataStore
{
    private static string ConnectionString => LibraryDb.ConnectionString;

    public static CachedCdMetadata? GetCdMetadata(string discId)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT ReleaseMbid, Artist, Album, Year, TracksJson, CoverArt, Genre, LookupVersion FROM CdMetadataCache WHERE DiscId = @id";
        cmd.Parameters.AddWithValue("@id", discId);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new CachedCdMetadata
        {
            DiscId = discId,
            ReleaseMbid = reader.IsDBNull(0) ? null : reader.GetString(0),
            Artist = reader.IsDBNull(1) ? null : reader.GetString(1),
            Album = reader.IsDBNull(2) ? null : reader.GetString(2),
            Year = reader.IsDBNull(3) ? null : (uint?)reader.GetInt32(3),
            TracksJson = reader.IsDBNull(4) ? null : reader.GetString(4),
            CoverArt = reader.IsDBNull(5) ? null : (byte[])reader[5],
            Genre = reader.IsDBNull(6) ? null : reader.GetString(6),
            LookupVersion = reader.IsDBNull(7) ? 0 : (int)reader.GetInt64(7),
        };
    }

    public static void SaveCdMetadata(CachedCdMetadata meta)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO CdMetadataCache
                (DiscId, ReleaseMbid, Artist, Album, Year, TracksJson, CoverArt, Genre, LookupVersion, CachedAt)
            VALUES
                (@id, @mbid, @artist, @album, @year, @tracks, @art, @genre, @lookupVersion, @now)
            """;
        cmd.Parameters.AddWithValue("@id", meta.DiscId);
        cmd.Parameters.AddWithValue("@mbid", (object?)meta.ReleaseMbid ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@artist", (object?)meta.Artist ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@album", (object?)meta.Album ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@year", meta.Year.HasValue ? (object)(int)meta.Year.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@tracks", (object?)meta.TracksJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@art", (object?)meta.CoverArt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@genre", (object?)meta.Genre ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lookupVersion", meta.LookupVersion);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }
}

public class CachedCdMetadata
{
    /// <summary>
    /// The lookup pipeline that produced current rows. A row saved at this version is the
    /// settled answer even when art/genre are null (the archive genuinely has none) - only
    /// rows from an OLDER pipeline re-fetch. Bump when the lookup learns to fetch more.
    /// </summary>
    public const int CurrentLookupVersion = 2;

    public string DiscId { get; set; } = "";
    public string? ReleaseMbid { get; set; }
    public string? Artist { get; set; }
    public string? Album { get; set; }
    public string? Genre { get; set; }
    public uint? Year { get; set; }
    public string? TracksJson { get; set; }
    public byte[]? CoverArt { get; set; }
    public int LookupVersion { get; set; }
}
