// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// What each window shows, kept as text files a reviewer can read.
///
/// Each test opens the real window, headless, on a known library, writes down everything on it
/// (<see cref="UiSurface"/>), and compares that with the committed file. A change that only
/// moves code leaves every file the same. A change to what a person sees changes a file, and
/// that file's diff is the change to review.
///
/// To accept a change on purpose: run the suite once with <c>ORGZ_UPDATE_UI_GOLDEN=1</c>, read
/// the diff of <c>OrgZ.Tests/Fixtures/ui-surface</c>, and commit it with the change.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class UiSurfaceGoldenTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    private static string GoldenFolder()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "OrgZ.csproj")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return Path.Combine(dir ?? throw new InvalidOperationException("Repository root not found"), "OrgZ.Tests", "Fixtures", "ui-surface");
    }

    private static string ThisSystem => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    /// <summary>The file every system shares.</summary>
    private static string SharedGolden(string name) => Path.Combine(GoldenFolder(), name + ".golden.txt");

    /// <summary>
    /// The file for this system alone. A few windows are meant to differ by system (Windows
    /// says "system tray", the others "notification area"); such a window has one of these
    /// beside the shared file, and it is the one compared on that system.
    /// </summary>
    private static string SystemGolden(string name) => Path.Combine(GoldenFolder(), $"{name}.golden.{ThisSystem}.txt");

    /// <summary>
    /// The wordings that are meant to differ by system, as (Windows, macOS, Linux). The shared
    /// golden files are written in the Windows words. On another system the window must show
    /// that system's words and none of the Windows ones; its text is then put into the Windows
    /// words and compared with the same file. A new per-system wording is added here.
    /// </summary>
    private static readonly (string Windows, string MacOS, string Linux)[] SystemWords =
    [
        ("Show in Explorer", "Show in Finder", "Show in File Manager"),
        ("Minimize to system tray on close", "Keep running in the menu bar on close", "Minimize to notification area on close"),
    ];

    private static string InWindowsWords(string shown)
    {
        if (OperatingSystem.IsWindows())
        {
            return shown;
        }

        foreach (var (windows, macOS, linux) in SystemWords)
        {
            Assert.DoesNotContain(windows, shown);
            shown = shown.Replace(OperatingSystem.IsMacOS() ? macOS : linux, windows, StringComparison.Ordinal);
        }

        return shown;
    }

    /// <summary>
    /// Takes out what differs from run to run and from computer to computer: the session's
    /// temp folder, the sample music folder, the direction of the slashes in a path, the
    /// version number, and text that is worked out from the clock.
    /// </summary>
    private string Tidy(string text)
    {
        text = text.Replace(_session.Root, "<session>", StringComparison.OrdinalIgnoreCase)
            .Replace(UxSession.MusicRoot, "<music>", StringComparison.Ordinal)
            .Replace('\\', '/')
            .Replace("v" + App.Version, "v<version>", StringComparison.Ordinal)
            .Replace(App.Version, "<version>", StringComparison.Ordinal);

        text = System.Text.RegularExpressions.Regex.Replace(text, "Next check: [^\"]*", "Next check: <when>");
        return System.Text.RegularExpressions.Regex.Replace(text, @"\(\d+[a-z]+ ago\)", "(<age> ago)");
    }

    private Task CheckAsync(string name, Func<Window> build) => CheckAsync(name, build, window => UiSurface.Describe(window, Tidy));

    /// <summary>
    /// The same check for what a gesture brings up. <paramref name="gesture"/> does what a
    /// person does (a click, a key) and returns the thing that appeared.
    /// </summary>
    private Task CheckGestureAsync(string name, Func<Window> build, Func<Window, Avalonia.LogicalTree.ILogical> gesture)
    {
        Avalonia.LogicalTree.ILogical? shown = null;

        return CheckAsync(name, build, window =>
        {
            if (shown is null)
            {
                shown = gesture(window);
                UxSession.Settle();
            }

            return UiSurface.DescribePart(shown, Tidy);
        });
    }

    private async Task CheckAsync(string name, Func<Window> build, Func<Window, string> read)
    {
        var actual = await _session.WithWindowAsync(build, window =>
        {
            // Read until two readings in a row agree: a view that is still loading has not
            // finished changing.
            var reading = read(window);
            for (var again = 0; again < 20; again++)
            {
                UxSession.Settle();
                var next = read(window);
                if (next == reading)
                {
                    break;
                }

                reading = next;
            }

            return reading;
        });
        var shared = SharedGolden(name);
        var own = SystemGolden(name);

        static string Read(string path) => File.ReadAllText(path).Replace("\r\n", "\n");

        // The same text in the Windows words. On Windows it is the text itself.
        var common = InWindowsWords(actual);

        if (Environment.GetEnvironmentVariable("ORGZ_UPDATE_UI_GOLDEN") == "1")
        {
            Directory.CreateDirectory(GoldenFolder());

            // Windows writes the shared file. Another system writes a file of its own only
            // when the window differs by more than the known wordings, and writes it in its
            // own words.
            if (OperatingSystem.IsWindows() || !File.Exists(shared))
            {
                File.WriteAllText(shared, common);
            }
            else if (Read(shared) != common)
            {
                File.WriteAllText(own, actual);
            }

            return;
        }

        if (File.Exists(own))
        {
            Assert.Equal(Read(own), actual);
            return;
        }

        Assert.True(File.Exists(shared), $"No golden file for '{name}'. Run once with ORGZ_UPDATE_UI_GOLDEN=1 and commit {shared}.");
        Assert.Equal(Read(shared), common);
    }

    private static MainWindow MainWindowOn(string view, Action<ViewModels.MainWindowViewModel>? seed = null)
    {
        var window = new MainWindow(screenshotMode: true);
        var vm = window.ViewModel;
        vm.SetItems(UxSession.SampleLibrary());
        seed?.Invoke(vm);
        vm.SelectedSidebarItem = vm.LibraryItems.Concat(vm.PlaylistItems).First(i => i.ViewConfigKey == view);
        vm.RefreshView();
        vm.UpdateData();
        return window;
    }

    // ── The main window ───────────────────────────────────────

    [Fact]
    public Task Main_window_music() => CheckAsync("main-music", () => MainWindowOn("Music"));

    [Fact]
    public Task Main_window_favorites() => CheckAsync("main-favorites", () => MainWindowOn("Favorites"));

    [Fact]
    public Task Main_window_radio() => CheckAsync("main-radio", () => MainWindowOn("Radio"));

    [Fact]
    public Task Main_window_search() => CheckAsync("main-music-search", () => MainWindowOn("Music", vm => vm.SearchText = "hairpins"));

    [Fact]
    public Task Main_window_with_no_library() => CheckAsync("main-empty", () =>
    {
        var window = new MainWindow(screenshotMode: true);
        window.ViewModel.SelectedSidebarItem = window.ViewModel.LibraryItems.First(i => i.ViewConfigKey == "Music");
        window.ViewModel.UpdateData();
        return window;
    });

    // ── Gestures on the main window ───────────────────────────

    /// <summary>Right-clicks the row at <paramref name="index"/> of the main grid and returns the menu that opens.</summary>
    private static Avalonia.LogicalTree.ILogical RightClickRow(Window window, int index)
    {
        var grid = window.GetVisualDescendants().OfType<DataGrid>().First(g => g.IsEffectivelyVisible && g.Name == "MediaDataGrid");
        var row = grid.GetVisualDescendants().OfType<DataGridRow>().First(r => r.Index == index);
        var at = row.TranslatePoint(new Avalonia.Point(120, row.Bounds.Height / 2), window) ?? throw new InvalidOperationException("The row is not on screen");

        window.MouseDown(at, Avalonia.Input.MouseButton.Right);
        window.MouseUp(at, Avalonia.Input.MouseButton.Right);
        UxSession.Settle();

        var menu = grid.ContextMenu ?? throw new InvalidOperationException("The grid has no right-click menu");
        Assert.True(menu.IsOpen, "The right-click did not open a menu");
        return menu;
    }

    [Fact]
    public Task Right_click_on_a_music_row() => CheckGestureAsync("gesture-music-row-menu", () => MainWindowOn("Music"), window => RightClickRow(window, 2));

    [Fact]
    public Task Right_click_on_a_favorites_row() => CheckGestureAsync("gesture-favorites-row-menu", () => MainWindowOn("Favorites"), window => RightClickRow(window, 1));

    /// <summary>Another OrgZ library mounted from the network, with two playlists.</summary>
    private static MainWindow MainWindowWithShare()
    {
        var window = new MainWindow(screenshotMode: true);
        var vm = window.ViewModel;

        var share = new OrgZ.Services.Sharing.DiscoveredShare("Studio Library", "studio.local", 7391, "10.0.0.24");
        var source = $"share:{share.Key}";

        var tracks = UxSession.SampleLibrary()
            .Where(i => i.Kind == MediaKind.Music)
            .Select(t => new MediaItem
            {
                Id = $"{source}/{t.Id}",
                Kind = MediaKind.Music,
                Title = t.Title,
                Artist = t.Artist,
                Album = t.Album,
                Track = t.Track,
                Duration = t.Duration,
                Extension = t.Extension,
                Source = source,
                StreamUrl = $"{share.BaseUrl}/stream",
                IsAnalyzed = true,
            })
            .ToList();

        var playlists = new List<OrgZ.Services.Sharing.ShareDiscovery.SharePlaylist>
        {
            new("Favorites", tracks.Take(2).Select(t => t.Id).ToList(), "favorites"),
            new("Night Drive", tracks.Skip(3).Select(t => t.Id).ToList()),
        };

        vm.SetItems([]);
        vm.MountShareForScreenshots(share, tracks, playlists);
        vm.SelectedSidebarItem = vm.ShareItems.First();
        vm.UpdateData();
        return window;
    }

    /// <summary>
    /// Right-clicks the sidebar entry named <paramref name="name"/> and returns the menu that
    /// opens. The sidebar builds these menus at the click, so the menu is taken from the
    /// "opened" event it raises.
    /// </summary>
    private static Avalonia.LogicalTree.ILogical RightClickSidebarEntry(Window window, string name)
    {
        ContextMenu? opened = null;
        using var watch = MenuBase.OpenedEvent.AddClassHandler<ContextMenu>((menu, _) => opened = menu);

        var entry = window.GetVisualDescendants().OfType<TreeViewItem>().First(i => i.IsEffectivelyVisible && i.DataContext is SidebarItem { Name: var n } && n == name);
        var at = entry.TranslatePoint(new Avalonia.Point(40, 10), window) ?? throw new InvalidOperationException("The sidebar entry is not on screen");

        window.MouseDown(at, Avalonia.Input.MouseButton.Right);
        window.MouseUp(at, Avalonia.Input.MouseButton.Right);
        UxSession.Settle();

        return opened ?? throw new InvalidOperationException($"The right-click on '{name}' did not open a menu");
    }

    [Fact]
    public Task Right_click_on_a_shared_playlist() => CheckGestureAsync("gesture-share-playlist-menu", MainWindowWithShare, window => RightClickSidebarEntry(window, "Night Drive"));

    // ── Dialogs ───────────────────────────────────────────────

    [Fact]
    public Task Confirm_dialog() => CheckAsync("dialog-confirm", () => new ConfirmDialog("Remove From Library", "Delete 3 tracks from disk?", "Delete"));

    [Fact]
    public Task Confirm_dialog_without_cancel() => CheckAsync("dialog-confirm-no-cancel", () => new ConfirmDialog("Sync Complete", "12 tracks copied.", "OK", showCancel: false));

    [Fact]
    public Task Playlist_name_dialog() => CheckAsync("dialog-playlist-name", () => new PlaylistNameDialog("Night Drive"));

    [Fact]
    public Task AirPlay_password_dialog() => CheckAsync("dialog-airplay-password", () => new AirPlayPasswordDialog("Living Room"));

    [Fact]
    public Task Device_picker_dialog() => CheckAsync("dialog-device-picker", () => new DevicePickerDialog(["OrgZ iPod (Classic 6G)", "NIGHTDRIVE (Rockbox)", "Shuffle 2G"], "Send to Device", "Choose where these tracks should go."));

    [Fact]
    public Task Rip_options_dialog() => CheckAsync("dialog-rip-options", () => new RipOptionsDialog(CdRipOptions.Default));

    [Fact]
    public Task Burn_disc_dialog() => CheckAsync("dialog-burn-disc", () => new BurnDiscDialog(["I:", "F:"], trackCount: 14, totalLength: TimeSpan.FromMinutes(58) + TimeSpan.FromSeconds(12), totalDataBytes: 612_000_000, initialTitle: "Night Drive", probeAsync: null));

    [Fact]
    public Task Sync_settings_dialog() => CheckAsync("dialog-sync-settings", () => new SyncSettingsDialog("OrgZ iPod", supportsPodcasts: true, supportsAudiobooks: true, supportsPlaylists: true, supportsTrackAdd: true, playlists: [(1, "Night Drive"), (2, "Eurobeat"), (3, "Workout")], current: new SyncPlan()));

    [SkippableFact]
    public Task Media_info_dialog_for_a_track()
    {
        // The equalizer list in this window comes from libVLC. Without it the window is not
        // what the app shows.
        Skip.IfNot(_session.AudioLibraryLoaded, "libVLC is not on this computer");

        return CheckAsync("dialog-media-info-track", () =>
        {
            var library = UxSession.SampleLibrary();
            return new MediaInfoDialog(library[2], library);
        });
    }

    [SkippableFact]
    public Task Media_info_dialog_for_an_audiobook()
    {
        Skip.IfNot(_session.AudioLibraryLoaded, "libVLC is not on this computer");

        return CheckAsync("dialog-media-info-audiobook", () =>
        {
            var book = new MediaItem
            {
                Id = "book-1",
                Kind = MediaKind.Audiobook,
                Title = "The Long Book",
                Artist = "A. Author",
                Album = "The Long Book",
                Composer = "N. Narrator",
                Genre = "Audiobook",
                Year = 2021,
                Duration = new TimeSpan(9, 12, 30),
                FilePath = Path.Combine(UxSession.MusicRoot, "Audiobooks", "The Long Book.m4b"),
                FileName = "The Long Book.m4b",
                Extension = ".m4b",
                FileSize = 264_000_000,
                Bitrate = 64,
                SampleRate = 44100,
                AudioChannels = 1,
                DateAdded = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local),
                IsAnalyzed = true,
            };

            return new MediaInfoDialog(book, [book]);
        });
    }

    [Fact]
    public Task Settings_dialog() => CheckAsync("dialog-settings", () => new SettingsDialog(UxSession.SampleLibrary(), OrgZ.Services.DeviceHelper.DeviceHelperClient.None));

    [Fact]
    public Task Message_log_dialog() => CheckAsync("dialog-message-log", () => new MessageLogDialog(["First message", "Second message"]));

    [Fact]
    public Task Mini_player() => CheckAsync("mini-player", () =>
    {
        var main = new MainWindow(screenshotMode: true);
        main.ViewModel.SetItems(UxSession.SampleLibrary());
        return new MiniPlayerWindow { DataContext = main.ViewModel };
    });
}
