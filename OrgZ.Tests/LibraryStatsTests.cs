// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services;
using OrgZ.Services.Podcast;

namespace OrgZ.Tests;

/// <summary>
/// The numbers of the Statistics tab, from a library made for the test and from real files
/// on disk. The audiobook count also reads the record of acquired books, which is in the
/// library database: the class has a database folder of its own, so the books of the person
/// who runs the test are not counted.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class LibraryStatsTests : IDisposable
{
    private readonly string _library = Path.Combine(Path.GetTempPath(), "OrgZ-LibraryStats-" + Guid.NewGuid().ToString("N"));
    private readonly string _database = Path.Combine(Path.GetTempPath(), "OrgZ-LibraryStats-db-" + Guid.NewGuid().ToString("N"));

    public LibraryStatsTests()
    {
        Directory.CreateDirectory(_library);
        Directory.CreateDirectory(_database);
        OrgZ.Services.Media.AcquisitionStore.OverrideCacheDirectory(_database);
        OrgZ.Services.Media.AcquisitionStore.EnsureCreated();
    }

    public void Dispose()
    {
        OrgZ.Services.Media.AcquisitionStore.OverrideCacheDirectory(null);
        TestTemp.Delete(_library);
        TestTemp.Delete(_database);
    }

    private static MediaItem Song(string artist, string album, string extension, long bytes, int seconds, bool favorite = false) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Kind = MediaKind.Music,
        Title = "Song",
        Artist = artist,
        Album = album,
        Extension = extension,
        FileSize = bytes,
        Duration = TimeSpan.FromSeconds(seconds),
        IsFavorite = favorite,
    };

    private static MediaItem Station(string? genre, string? codec, string? country, bool favorite = false) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Kind = MediaKind.Radio,
        Title = "Station",
        Tags = genre,
        Codec = codec,
        Country = country,
        IsFavorite = favorite,
    };

    [Fact]
    public void Music_numbers_count_songs_only()
    {
        List<MediaItem> library =
        [
            Song("Air", "Moon Safari", ".flac", 30_000, 240, favorite: true),
            Song("Air", "Moon Safari", ".flac", 20_000, 180),
            Song("Air", "Talkie Walkie", ".mp3", 5_000, 200),
            Song("Boards of Canada", "Geogaddi", ".mp3", 4_000, 100, favorite: true),
            Song("Boards of Canada", "Geogaddi", ".MP3", 1_000, 80),
            Station("Ambient", "audio/mpeg", "France", favorite: true),
        ];

        var music = LibraryStats.ForMusic(library);

        Assert.Equal(5, music.Songs);
        Assert.Equal(2, music.Artists);
        Assert.Equal(3, music.Albums);
        Assert.Equal(2, music.Favorites);
        Assert.Equal(TimeSpan.FromSeconds(800), music.Duration);
        Assert.Equal(60_000, music.Bytes);
    }

    [Fact]
    public void File_types_are_one_row_per_type_whatever_the_case_most_files_first()
    {
        List<MediaItem> library =
        [
            Song("A", "A", ".flac", 30_000, 1),
            Song("A", "A", ".mp3", 5_000, 1),
            Song("A", "A", ".MP3", 1_000, 1),
            Song("A", "A", ".Mp3", 2_000, 1),
            Song("A", "A", "", 99, 1),
        ];

        var types = LibraryStats.ForMusic(library).FileTypes;

        Assert.Equal([new LibraryStats.Group(".MP3", 3, 8_000), new LibraryStats.Group(".FLAC", 1, 30_000)], types);
    }

    [Fact]
    public void Radio_numbers_count_stations_only_and_name_a_station_with_no_genre()
    {
        List<MediaItem> library =
        [
            Station("Ambient", "audio/mpeg", "France", favorite: true),
            Station("Ambient", "audio/aacp", "France"),
            Station(null, "audio/mpeg", "Canada"),
            Station("  ", null, null),
            Song("Air", "Moon Safari", ".flac", 1, 1, favorite: true),
        ];

        var radio = LibraryStats.ForRadio(library);

        Assert.Equal(4, radio.Stations);
        Assert.Equal(1, radio.Favorites);
        Assert.Equal(2, radio.Countries);
        Assert.Equal([new LibraryStats.Group("Ambient", 2, 0), new LibraryStats.Group("—", 2, 0)], radio.Genres);

        // A station with no codec is in no codec row. The label is the one the grid shows.
        Assert.Equal([new LibraryStats.Group("MP3", 2, 0), new LibraryStats.Group("AAC+", 1, 0)], radio.Codecs);
    }

    [Fact]
    public void An_empty_library_has_zeros_and_no_rows()
    {
        var music = LibraryStats.ForMusic([]);
        var radio = LibraryStats.ForRadio([]);

        Assert.Equal((0, 0, 0, 0, TimeSpan.Zero, 0L), (music.Songs, music.Artists, music.Albums, music.Favorites, music.Duration, music.Bytes));
        Assert.Empty(music.FileTypes);
        Assert.Equal((0, 0, 0), (radio.Stations, radio.Favorites, radio.Countries));
        Assert.Empty(radio.Genres);
        Assert.Empty(radio.Codecs);
    }

    private void Download(string relativePath, int bytes)
    {
        var path = Path.Combine(PodcastSettings.DownloadDir(_library)!, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    [Fact]
    public void Podcast_downloads_count_audio_files_as_episodes_and_every_file_as_space()
    {
        Download(Path.Combine("Show One", "episode-1.mp3"), 1_000);
        Download(Path.Combine("Show One", "episode-2.M4A"), 2_000);
        Download(Path.Combine("Show Two", "deep", "episode-9.ogg"), 300);
        Download(Path.Combine("Show Two", "episode-3.flac"), 40);
        Download(Path.Combine("Show One", "cover.png"), 500);
        Download(Path.Combine("Show Two", "episode-4.mp3.partial"), 7);

        var downloads = LibraryStats.ForPodcastDownloads(_library);

        Assert.Equal(4, downloads.Episodes);
        Assert.Equal(3_847, downloads.Bytes);
    }

    [Fact]
    public void A_library_with_no_download_folder_has_no_podcast_downloads()
    {
        Assert.Equal(new LibraryStats.PodcastDownloads(0, 0), LibraryStats.ForPodcastDownloads(_library));
        Assert.Equal(new LibraryStats.PodcastDownloads(0, 0), LibraryStats.ForPodcastDownloads(""));
    }

    [Fact]
    public void Audiobooks_are_counted_as_whole_books_with_their_files_as_chapters()
    {
        MediaItem Chapter(string book, string author, int number, int seconds, long bytes) => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = MediaKind.Audiobook,
            Title = "Chapter " + number,
            Album = book,
            Artist = author,
            Track = (uint)number,
            FilePath = Path.Combine(_library, "Audiobooks", author, book, $"{number:00}.mp3"),
            FileName = $"{number:00}.mp3",
            Duration = TimeSpan.FromSeconds(seconds),
            FileSize = bytes,
        };

        List<MediaItem> library =
        [
            Chapter("Dune", "Frank Herbert", 1, 600, 1_000),
            Chapter("Dune", "Frank Herbert", 2, 900, 2_000),
            Chapter("Emma", "Jane Austen", 1, 300, 400),
            Chapter("Persuasion", "JANE AUSTEN", 1, 200, 50),
            Song("Air", "Moon Safari", ".flac", 9_999, 9_999),
        ];

        var books = LibraryStats.ForAudiobooks(_library, library);

        Assert.Equal(3, books.Books);
        Assert.Equal(2, books.Authors);
        Assert.Equal(4, books.Chapters);
        Assert.Equal(TimeSpan.FromSeconds(2_000), books.Duration);
        Assert.Equal(3_450, books.Bytes);
    }
}
