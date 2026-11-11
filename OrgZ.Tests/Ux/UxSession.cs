// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// One test's private copy of everything the real windows read: settings, the library
/// database, the music folder and the background service. A window built inside a session
/// sees an empty, known world and never the developer's own library.
///
/// The state is process-wide, so every class that opens a session joins
/// <see cref="LibraryDbCollection"/>: that collection runs alone, after every parallel test
/// has finished.
/// </summary>
internal sealed class UxSession : IDisposable
{
    private readonly string _previousFolder = App.FolderPath;

    /// <summary>The folder that holds this session's settings, database and music folder.</summary>
    public string Root { get; } = Directory.CreateTempSubdirectory("orgz-ux-").FullName;

    public UxSession()
    {
        var library = Path.Combine(Root, "library");
        Directory.CreateDirectory(library);

        Settings.OverrideSettingsDirectory(Path.Combine(Root, "settings"));
        Settings.Clear();
        WindowSizeTracker.ReloadForTesting();

        LibraryDb.OverrideDirectory(library);
        MediaCache.EnsureCreated();
        OrgZ.Services.Podcast.PodcastCache.EnsureCreated();
        OrgZ.Services.Media.AcquisitionStore.EnsureCreated();

        App.FolderPath = library;

        // The share name defaults to the computer's name.
        Settings.Set("OrgZ.Services.Sharing.Name", "OrgZ Library");

        // The helper listens on a machine-wide pipe; a window must not reach a real service.
        OrgZ.Services.DeviceHelper.DeviceHelperClient.OfflineForScreenshots = true;

        // The running app always has the audio library loaded, and some windows read from it
        // (the equalizer presets in Get Info). Loaded here so a window shows the same thing
        // whether or not an earlier test happened to load it.
        AudioLibraryLoaded = LoadAudioLibrary();
    }

    /// <summary>False on a computer that has no libVLC. A window that reads from it then shows less than the app does.</summary>
    public bool AudioLibraryLoaded { get; }

    private static bool LoadAudioLibrary()
    {
        try
        {
            LibVLCSharp.Shared.Core.Initialize();
            using var probe = new LibVLCSharp.Shared.Equalizer();
            return probe.PresetCount > 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or LibVLCSharp.Shared.VLCException or InvalidOperationException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        OrgZ.Services.DeviceHelper.DeviceHelperClient.OfflineForScreenshots = false;
        App.FolderPath = _previousFolder;
        LibraryDb.OverrideDirectory(null);
        Settings.OverrideSettingsDirectory(null);
        WindowSizeTracker.ReloadForTesting();

        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Builds a window on the UI thread, shows it, lets it settle, hands it to
    /// <paramref name="use"/>, and closes it.
    /// </summary>
    public Task<T> WithWindowAsync<T>(Func<Window> build, Func<Window, T> use, double width = 1280, double height = 800)
        => HeadlessUi.RunAsync(() =>
        {
            // Dates, times and numbers are written the same way on every computer.
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            var uiCulture = System.Globalization.CultureInfo.CurrentUICulture;
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");

            var window = build();

            if (window is MainWindow)
            {
                window.SizeToContent = SizeToContent.Manual;
                window.Width = width;
                window.Height = height;
            }

            window.Show();
            try
            {
                Settle();
                return use(window);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                System.Globalization.CultureInfo.CurrentCulture = culture;
                System.Globalization.CultureInfo.CurrentUICulture = uiCulture;
            }
        });

    /// <summary>
    /// Runs layout and queued work until the window stops changing. One pass is not enough:
    /// several views load on a background thread and post the result back.
    /// </summary>
    public static void Settle()
    {
        for (var pass = 0; pass < 8; pass++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(25);
        }

        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Where the sample library's files claim to be. Nothing reads them.</summary>
    public static readonly string MusicRoot = OperatingSystem.IsWindows() ? "D:" + Path.DirectorySeparatorChar + "Music" : "/home/orgz/Music";

    /// <summary>A small library with one of each case a column has to show.</summary>
    public static List<MediaItem> SampleLibrary()
    {
        var root = MusicRoot;

        MediaItem Track(string artist, string album, uint track, string title, int minutes, int seconds, uint year, string genre, int? rating = null, bool favorite = false)
            => new()
            {
                Id = $"{artist}/{album}/{track}",
                Kind = MediaKind.Music,
                Title = title,
                Artist = artist,
                Album = album,
                Year = year,
                Genre = genre,
                Track = track,
                TotalTracks = 3,
                Duration = new TimeSpan(0, minutes, seconds),
                Rating = rating,
                IsFavorite = favorite,
                FilePath = Path.Combine(root, artist, album, $"{track:00} - {title}.flac"),
                FileName = $"{track:00} - {title}.flac",
                Extension = ".flac",
                FileSize = (minutes * 60 + seconds) * 110_000L,
                Bitrate = 900,
                SampleRate = 44100,
                AudioChannels = 2,
                // Local, not UTC: the dialogs show local time, and a UTC value would read
                // differently on a computer in another time zone.
                DateAdded = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local),
                IsAnalyzed = true,
            };

        return
        [
            Track("Fox Council", "First Light", 1, "Dawn Patrol", 3, 41, 2024, "Electronic", rating: 5, favorite: true),
            Track("Fox Council", "First Light", 2, "Glass Harbor", 4, 7, 2024, "Electronic", rating: 3),
            Track("Fox Council", "First Light", 3, "The Long Way Round", 65, 0, 2024, "Electronic"),
            Track("Night Drive", "Akina Pass", 1, "Downhill", 5, 12, 2019, "Eurobeat", rating: 4),
            Track("Night Drive", "Akina Pass", 2, "Guard Rail", 4, 58, 2019, "Eurobeat"),
            Track("Night Drive", "Akina Pass", 3, "Five Hairpins", 6, 1, 2019, "Eurobeat", favorite: true),
            Station("Akina FM", "Eurobeat", "Japan", "JP", 192, favorite: true),
            Station("Harbor Jazz", "Jazz", "Canada", "CA", 128),
        ];

        static MediaItem Station(string name, string genre, string country, string code, int bitrate, bool favorite = false)
            => new()
            {
                Id = $"radio:{name}",
                Kind = MediaKind.Radio,
                Title = name,
                Tags = genre,
                Country = country,
                CountryCode = code,
                Bitrate = bitrate,
                Codec = "audio/mpeg",
                Votes = 10,
                IsFavorite = favorite,
                StreamUrl = "https://example.invalid/stream",
                HomepageUrl = "https://example.invalid/",
            };
    }
}
