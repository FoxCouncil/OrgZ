// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Services;

/// <summary>
/// The changes the Get Info window makes to one item, and where each is stored: the file's
/// tags, the file's artwork, the library database, the radio state. The window reads its
/// controls into the records here and holds no file or database call of its own.
/// </summary>
internal static class MediaItemEdits
{
    /// <summary>The Info tab of a track or an audiobook.</summary>
    internal sealed record Tags(string Title, string? Artist, string? Album, uint? Year, uint? Track, uint? TotalTracks, uint? Disc, uint? TotalDiscs, string? Genre, string? Composer, string? Comment, uint? Bpm)
    {
        /// <summary>
        /// From the text of the boxes. The title is trimmed and never null. An empty box is
        /// "no value". A number box holds a whole number above zero, or it is "no value".
        /// </summary>
        internal static Tags FromText(string? title, string? artist, string? album, string? year, string? track, string? totalTracks, string? disc, string? totalDiscs, string? genre, string? composer, string? comment, string? bpm)
            => new(title?.Trim() ?? "", Text(artist), Text(album), Number(year), Number(track), Number(totalTracks), Number(disc), Number(totalDiscs), Text(genre), Text(composer), Text(comment), Number(bpm));
    }

    /// <summary>The Station tab. Only the name of a bundled station is kept; a station the user added keeps all four.</summary>
    internal sealed record Station(string? Title, string? StreamUrl, string? Tags, string? Homepage);

    /// <summary>The Options tab.</summary>
    internal sealed record Options(int VolumeAdjustment, string? EqPreset, int? Rating, bool UseStartTime, bool UseStopTime, TimeSpan? StartTime, TimeSpan? StopTime);

    /// <summary>A chosen artwork change that waits for the save. No data: remove the artwork.</summary>
    internal sealed record Artwork(byte[]? Data, string? MimeType);

    /// <summary>An empty box is "no value"; other text is trimmed.</summary>
    internal static string? Text(string? typed) => string.IsNullOrWhiteSpace(typed) ? null : typed.Trim();

    /// <summary>A whole number above zero, or "no value".</summary>
    internal static uint? Number(string? typed) => uint.TryParse(typed, out var number) && number > 0 ? number : null;

    /// <summary>
    /// Reads and checks an image file the user chose. Null with a reason when the file is not
    /// a picture OrgZ can store.
    /// </summary>
    internal static Artwork? LoadArtwork(string imagePath, out string? error)
    {
        var loaded = AlbumArtWriter.LoadImage(imagePath, out var data);
        if (!loaded.Ok)
        {
            error = loaded.Error;
            return null;
        }

        error = null;
        return new Artwork(data, AlbumArtWriter.MimeTypeFor(data));
    }

    /// <summary>Stores an artwork change in the file. Null when it is stored; else the reason it is not.</summary>
    internal static string? StoreArtwork(string filePath, Artwork change)
    {
        var result = change.Data is null
            ? AlbumArtWriter.RemoveArtwork(filePath)
            : AlbumArtWriter.SetArtwork(filePath, change.Data, change.MimeType!);

        return result.Ok ? null : result.Error;
    }

    /// <summary>
    /// Stores the tabs of one item. <paramref name="tags"/> is given for a track or an
    /// audiobook, <paramref name="station"/> for a radio station; a podcast episode has neither.
    /// </summary>
    internal static void Store(MediaItem item, Tags? tags, Station? station, Options options)
    {
        if (tags is not null)
        {
            StoreTags(item, tags);
        }
        else if (station is not null)
        {
            StoreStation(item, station);
        }

        item.VolumeAdjustment = options.VolumeAdjustment;
        item.EqPreset = options.EqPreset;
        item.Rating = options.Rating;
        item.UseStartTime = options.UseStartTime;
        item.UseStopTime = options.UseStopTime;
        item.StartTime = options.StartTime;
        item.StopTime = options.StopTime;

        // The Options tab's rating lands in the file as well as the DB (POPM / vorbis
        // RATING) - local library files only.
        if (item.Kind is MediaKind.Music or MediaKind.Audiobook && item.Source == null && !string.IsNullOrEmpty(item.FilePath))
        {
            var ratingPath = item.FilePath;
            var rating = item.Rating;
            Helpers.TaskObserver.FireAndForget(Task.Run(() => TagRating.WriteToFile(ratingPath, rating)), "rating tag write");
        }

        if (item.Kind == MediaKind.Radio && item.Source != "user")
        {
            // A bundled station reloads from the embedded catalogue every launch, and an
            // upserted Media row would be purged at startup anyway (RemoveLegacyRadioSources).
            // Its rename persists in the RadioState overlay instead.
            RadioStore.SetRadioTitle(item.Id, item.Title);
        }
        // Podcasts aren't persisted in the main library cache yet, so skip the
        // upsert -- saving an Options edit on a podcast still updates the live
        // MediaItem, just not the DB. (The deeper consolidation will route
        // podcasts through MediaCache like everything else.)
        else if (item.Kind != MediaKind.Podcast)
        {
            MediaCache.UpsertMusic(item);
        }
    }

    private static void StoreTags(MediaItem item, Tags tags)
    {
        try
        {
            AudioFileAnalyzer.WriteTagsAndReanalyze(
                item, tags.Title, tags.Artist, tags.Album, tags.Year, tags.Track, tags.TotalTracks, tags.Disc, tags.TotalDiscs,
                tags.Genre, tags.Composer, tags.Comment, tags.Bpm);
        }
        catch
        {
            // If tag writing fails, at least update the in-memory fields
            item.Title = tags.Title;
            item.Artist = tags.Artist;
            item.Album = tags.Album;
            item.Year = tags.Year;
            item.Track = tags.Track;
            item.TotalTracks = tags.TotalTracks;
            item.Disc = tags.Disc;
            item.TotalDiscs = tags.TotalDiscs;
            item.Genre = tags.Genre;
            item.Composer = tags.Composer;
            item.Comment = tags.Comment;
            item.Bpm = tags.Bpm;
        }
    }

    private static void StoreStation(MediaItem item, Station station)
    {
        item.Title = station.Title?.Trim();

        // User stations save the rest too; bundled ones reload catalogue values at launch.
        if (item.Source == "user")
        {
            var url = station.StreamUrl?.Trim();
            if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out _))
            {
                item.StreamUrl = url;
            }

            item.Tags = Text(station.Tags);
            item.HomepageUrl = Text(station.Homepage);
        }
    }

    /// <summary>The picture stored in a file's tags, as its bytes. Null when there is none or the file cannot be read.</summary>
    internal static byte[]? ReadEmbeddedArtwork(string filePath)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            if (file.Tag.Pictures?.Length > 0)
            {
                return file.Tag.Pictures[0].Data.Data;
            }
        }
        catch
        {
        }

        return null;
    }

    /// <summary>The bit depth the file itself states. Null when it states none or cannot be read.</summary>
    internal static int? ReadBitDepth(string filePath)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            return file.Properties.BitsPerSample > 0 ? file.Properties.BitsPerSample : null;
        }
        catch
        {
            return null;   // Unreadable file.
        }
    }
}
