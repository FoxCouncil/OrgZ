// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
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

    private async Task CheckAsync(string name, Func<Window> build)
    {
        var actual = await _session.WithWindowAsync(build, window =>
        {
            // Read until two readings in a row agree: a view that is still loading has not
            // finished changing.
            var reading = UiSurface.Describe(window, Tidy);
            for (var again = 0; again < 20; again++)
            {
                UxSession.Settle();
                var next = UiSurface.Describe(window, Tidy);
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

        if (Environment.GetEnvironmentVariable("ORGZ_UPDATE_UI_GOLDEN") == "1")
        {
            Directory.CreateDirectory(GoldenFolder());

            // Windows writes the shared file. Another system writes its own file only when
            // what it shows is not what the shared file says.
            if (OperatingSystem.IsWindows() || !File.Exists(shared))
            {
                File.WriteAllText(shared, actual);
            }
            else if (File.ReadAllText(shared).Replace("\r\n", "\n") != actual)
            {
                File.WriteAllText(own, actual);
            }

            return;
        }

        var path = File.Exists(own) ? own : shared;
        Assert.True(File.Exists(path), $"No golden file for '{name}'. Run once with ORGZ_UPDATE_UI_GOLDEN=1 and commit {path}.");

        var expected = File.ReadAllText(path).Replace("\r\n", "\n");
        Assert.Equal(expected, actual);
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

    [Fact]
    public Task Settings_dialog() => CheckAsync("dialog-settings", () => new SettingsDialog(UxSession.SampleLibrary()));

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
