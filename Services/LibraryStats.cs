// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.Audiobooks;
using OrgZ.Services.Podcast;

namespace OrgZ.Services;

/// <summary>
/// The numbers of the Statistics tab, worked out from the library with no window involved.
/// </summary>
internal static class LibraryStats
{
    /// <summary>One row of a breakdown: a label, how many, and their size on disk where that applies.</summary>
    internal sealed record Group(string Label, int Count, long Bytes);

    internal sealed record Music(int Songs, int Artists, int Albums, int Favorites, TimeSpan Duration, long Bytes, IReadOnlyList<Group> FileTypes);

    internal sealed record Radio(int Stations, int Favorites, int Countries, IReadOnlyList<Group> Genres, IReadOnlyList<Group> Codecs);

    /// <summary>Whole books, grouped as the Audiobooks shelf groups them. Chapters are files.</summary>
    internal sealed record Audiobooks(int Books, int Authors, int Chapters, TimeSpan Duration, long Bytes);

    internal sealed record PodcastDownloads(int Episodes, long Bytes);

    internal static Music ForMusic(IEnumerable<MediaItem> library)
    {
        var music = library.Where(i => i.Kind == MediaKind.Music).ToList();

        var fileTypes = music
            .Where(f => !string.IsNullOrEmpty(f.Extension))
            .GroupBy(f => f.Extension!.ToUpperInvariant())
            .OrderByDescending(g => g.Count())
            .Select(g => new Group(g.Key, g.Count(), g.Sum(f => f.FileSize ?? 0)))
            .ToList();

        return new Music(
            Songs: music.Count,
            Artists: music.Where(f => !string.IsNullOrEmpty(f.Artist)).Select(f => f.Artist).Distinct().Count(),
            Albums: music.Where(f => !string.IsNullOrEmpty(f.Album)).Select(f => f.Album).Distinct().Count(),
            Favorites: music.Count(f => f.IsFavorite),
            Duration: TimeSpan.FromTicks(music.Sum(x => x.Duration?.Ticks ?? 0)),
            Bytes: music.Sum(x => x.FileSize ?? 0),
            FileTypes: fileTypes);
    }

    internal static Radio ForRadio(IEnumerable<MediaItem> library)
    {
        var stations = library.Where(i => i.Kind == MediaKind.Radio).ToList();

        // Tags carries the canonical taxonomy display name (the bundled loader and the Add
        // Station dialog both write it).
        var genres = stations
            .GroupBy(s => string.IsNullOrWhiteSpace(s.Tags) ? "—" : s.Tags!)
            .OrderByDescending(g => g.Count())
            .Select(g => new Group(g.Key, g.Count(), 0))
            .ToList();

        var codecs = stations
            .Where(s => !string.IsNullOrEmpty(s.Codec))
            .GroupBy(s => s.CodecLabel)
            .OrderByDescending(g => g.Count())
            .Select(g => new Group(g.Key, g.Count(), 0))
            .ToList();

        return new Radio(
            Stations: stations.Count,
            Favorites: stations.Count(s => s.IsFavorite),
            Countries: stations.Where(s => !string.IsNullOrEmpty(s.Country)).Select(s => s.Country).Distinct().Count(),
            Genres: genres,
            Codecs: codecs);
    }

    /// <summary>
    /// Whole books, not files. A book that was acquired and then deleted from disk counts too,
    /// as on the Audiobooks shelf.
    /// </summary>
    internal static Audiobooks ForAudiobooks(string libraryFolder, IEnumerable<MediaItem> library)
    {
        var chapters = library.Where(i => i.Kind == MediaKind.Audiobook).ToList();
        var owned = AudiobookLibrary.AssembleOwned(libraryFolder, chapters);

        return new Audiobooks(
            Books: owned.Count,
            Authors: owned.Where(b => !string.IsNullOrEmpty(b.Author)).Select(b => b.Author).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            Chapters: chapters.Count,
            Duration: TimeSpan.FromTicks(owned.Sum(b => b.TotalDuration.Ticks)),
            Bytes: chapters.Sum(i => i.FileSize ?? 0));
    }

    /// <summary>
    /// Walks the podcast download folder. Only audio counts as an episode: the folder also
    /// holds cached artwork (thousands of pictures) and aborted .partial files. The size is of
    /// all files: it is the folder's real space on disk. Slow on a big folder, so the caller
    /// runs it off the UI thread.
    /// </summary>
    internal static PodcastDownloads ForPodcastDownloads(string libraryFolder)
    {
        var count = 0;
        long bytes = 0;
        var dir = PodcastSettings.DownloadDir(libraryFolder);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            try
            {
                string[] episodeExtensions = [".mp3", ".m4a", ".ogg", ".flac"];
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    if (episodeExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    {
                        count++;
                    }

                    try
                    {
                        bytes += new FileInfo(file).Length;
                    }
                    catch (IOException)
                    {
                    }
                }
            }
            catch (Exception)
            {
                // Best-effort: the caller shows what was counted up to the failure.
            }
        }

        return new PodcastDownloads(count, bytes);
    }
}
