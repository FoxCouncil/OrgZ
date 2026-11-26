// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// A command in the row menu acts on every selected row. Each test selects several rows of
/// the real main window with the mouse, opens the row menu with a right-click, picks an
/// entry of a submenu, and reads the result from what the window then shows.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class SelectionMenuTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    private static MainWindow MainWindowOnMusic()
    {
        var window = new MainWindow(screenshotMode: true);
        var vm = window.ViewModel;
        vm.SetItems(UxSession.SampleLibrary());
        vm.SelectedSidebarItem = vm.LibraryItems.First(i => i.ViewConfigKey == "Music");
        vm.RefreshView();
        vm.UpdateData();
        return window;
    }

    private static DataGrid MainGrid(Window window) => window.GetVisualDescendants().OfType<DataGrid>().First(g => g.IsEffectivelyVisible && g.Name == "MediaDataGrid");

    private static Point PointOnRow(Window window, int index)
    {
        var row = MainGrid(window).GetVisualDescendants().OfType<DataGridRow>().First(r => r.Index == index);
        return row.TranslatePoint(new Point(120, row.Bounds.Height / 2), window) ?? throw new InvalidOperationException("The row is not on screen");
    }

    /// <summary>Clicks the first row, shift-clicks the last, then right-clicks a row inside the selection.</summary>
    private static ContextMenu SelectRowsAndOpenMenu(Window window, int first, int last)
    {
        var from = PointOnRow(window, first);
        window.MouseDown(from, MouseButton.Left);
        window.MouseUp(from, MouseButton.Left);
        UxSession.Settle();

        var to = PointOnRow(window, last);
        window.MouseDown(to, MouseButton.Left, RawInputModifiers.Shift);
        window.MouseUp(to, MouseButton.Left, RawInputModifiers.Shift);
        UxSession.Settle();

        Assert.Equal(last - first + 1, MainGrid(window).SelectedItems.Count);

        var inside = PointOnRow(window, first + 1);
        window.MouseDown(inside, MouseButton.Right);
        window.MouseUp(inside, MouseButton.Right);
        UxSession.Settle();

        var menu = MainGrid(window).ContextMenu ?? throw new InvalidOperationException("The grid has no right-click menu");
        Assert.True(menu.IsOpen, "The right-click did not open a menu");
        Assert.Equal(last - first + 1, MainGrid(window).SelectedItems.Count);
        return menu;
    }

    private static void Pick(ContextMenu menu, string submenu, string entry)
    {
        var parent = menu.Items.OfType<MenuItem>().First(i => i.Header as string == submenu);

        // Opened as a pointer does it: a submenu that lists live things fills itself when it opens.
        parent.Open();
        UxSession.Settle();

        var item = parent.Items.OfType<MenuItem>().First(i => UiSurface.TextOf(i.Header) == entry);
        Assert.True(item.IsEffectivelyEnabled, $"'{entry}' is disabled");
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        // A click on an entry closes the menu.
        parent.Close();
        menu.Close();
        UxSession.Settle();
    }

    /// <summary>The Rating cell of each row the grid draws, top to bottom.</summary>
    private static List<string> RatingColumn(Window window)
        => UiSurface.Describe(window, text => text)
            .Split('\n')
            .Where(line => line.TrimStart().StartsWith("Row ", StringComparison.Ordinal))
            .Select(line => line[(line.LastIndexOf('|') + 1)..].Trim())
            .ToList();

    [Fact]
    public async Task A_rating_from_the_row_menu_goes_to_every_selected_row()
    {
        var shown = await _session.WithWindowAsync(MainWindowOnMusic, window =>
        {
            var before = RatingColumn(window);
            var menu = SelectRowsAndOpenMenu(window, 1, 3);
            Pick(menu, "Rating", "2 of 5 stars");
            return (Before: before, After: RatingColumn(window));
        });

        Assert.Equal(["5 of 5 stars", "3 of 5 stars", "-", "4 of 5 stars", "-"], shown.Before);
        Assert.Equal(["5 of 5 stars", "2 of 5 stars", "2 of 5 stars", "2 of 5 stars", "-"], shown.After);
    }

    [Fact]
    public async Task No_Rating_from_the_row_menu_clears_every_selected_row()
    {
        var shown = await _session.WithWindowAsync(MainWindowOnMusic, window =>
        {
            var menu = SelectRowsAndOpenMenu(window, 0, 3);
            Pick(menu, "Rating", "No Rating");
            return RatingColumn(window);
        });

        Assert.Equal(["-", "-", "-", "-", "-"], shown);
    }

    // ── Sync ──────────────────────────────────────────────────

    /// <summary>A library track with a real file, so a copy to a device has bytes to copy.</summary>
    private MediaItem LibraryTrack(uint number, string title)
    {
        var path = Path.Combine(_session.Root, "library", "Night Drive", "Akina Pass", $"{number:00} - {title}.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, System.Text.Encoding.ASCII.GetBytes("library " + title));

        return new MediaItem
        {
            Id = path,
            Kind = MediaKind.Music,
            Title = title,
            Artist = "Night Drive",
            Album = "Akina Pass",
            Track = number,
            Duration = TimeSpan.FromMinutes(4),
            FilePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".mp3",
            FileSize = new FileInfo(path).Length,
            ReplayGainTrackGainDb = 0,   // already measured: the sync has no loudness pass to run
            IsAnalyzed = true,
        };
    }

    /// <summary>A plain-files player (the Rockbox tier) on a folder of the session.</summary>
    private ConnectedDevice Player()
    {
        var mount = Path.Combine(_session.Root, "player");
        Directory.CreateDirectory(Path.Combine(mount, ".rockbox"));
        File.WriteAllText(Path.Combine(mount, ".rockbox", "rockbox-info.txt"), "Target: ipodvideo");
        return new ConnectedDevice { MountPath = mount, DeviceType = DeviceType.RockboxIPod, Name = "RBX" };
    }

    private static void WaitUntil(Func<bool> done, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "Timed out waiting for " + what);
            UxSession.Settle();
        }

        UxSession.Settle();
    }

    private static List<string> FilesUnder(string folder)
        => Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.mp3", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace(Path.DirectorySeparatorChar, '/')).Order(StringComparer.Ordinal).ToList()
            : [];

    [Fact]
    public async Task Sync_from_the_row_menu_copies_every_selected_track_to_the_device()
    {
        var player = Player();
        var library = new List<MediaItem> { LibraryTrack(1, "Downhill"), LibraryTrack(2, "Guard Rail"), LibraryTrack(3, "Five Hairpins"), LibraryTrack(4, "Last Corner") };

        var result = await _session.WithWindowAsync(() =>
        {
            var window = new MainWindow(screenshotMode: true);
            var vm = window.ViewModel;
            vm.SetItems(library);
            vm.SelectedSidebarItem = vm.LibraryItems.First(i => i.ViewConfigKey == "Music");
            vm.RefreshView();
            vm.UpdateData();
            return window;
        }, window =>
        {
            var vm = ((MainWindow)window).ViewModel;
            var connect = vm.ConnectDeviceForTests(player);
            WaitUntil(() => connect.IsCompleted, "the device to connect");

            // The three rows at the top of the grid, whichever tracks the view's order puts there.
            var picked = MainGrid(window).GetVisualDescendants().OfType<DataGridRow>().OrderBy(r => r.Index).Take(3).Select(r => "Night Drive/Akina Pass/" + ((MediaItem)r.DataContext!).FileName).Order(StringComparer.Ordinal).ToList();

            var menu = SelectRowsAndOpenMenu(window, 0, 2);
            Pick(menu, "Sync", player.SidebarLabel);
            WaitUntil(() => vm.StatusBar.MainStatus?.StartsWith("Synced", StringComparison.Ordinal) == true, "the sync to finish");

            return (Status: vm.StatusBar.MainStatus, Picked: picked, OnPlayer: FilesUnder(Path.Combine(player.MountPath, "Music")));
        });

        Assert.Equal(3, result.Picked.Count);
        Assert.Equal(result.Picked, result.OnPlayer);
        Assert.Equal("Synced 3 track(s) to RBX — 3 new.", result.Status);

        // The copies hold the library files' bytes.
        foreach (var file in result.OnPlayer)
        {
            Assert.Equal(File.ReadAllText(Path.Combine(_session.Root, "library", file)), File.ReadAllText(Path.Combine(player.MountPath, "Music", file)));
        }
    }

    [Fact]
    public async Task Sync_to_Library_from_the_row_menu_copies_every_selected_device_track()
    {
        var player = Player();

        MediaItem OnPlayer(uint number, string title)
        {
            var path = Path.Combine(player.MountPath, "Music", "Night Drive", "Akina Pass", $"{number:00} - {title}.mp3");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, System.Text.Encoding.ASCII.GetBytes("player " + title));

            return new MediaItem
            {
                Id = path,
                Kind = MediaKind.Music,
                Source = $"device:{player.MountPath}",
                Title = title,
                Artist = "Night Drive",
                Album = "Akina Pass",
                Track = number,
                Duration = TimeSpan.FromMinutes(4),
                FilePath = path,
                FileName = Path.GetFileName(path),
                Extension = ".mp3",
                FileSize = new FileInfo(path).Length,
                AudioBitrate = 320,
                IsAnalyzed = true,
            };
        }

        var result = await _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
        {
            var vm = ((MainWindow)window).ViewModel;
            var connect = vm.ConnectDeviceForTests(player);
            WaitUntil(() => connect.IsCompleted, "the device to connect");

            vm.SetItems([OnPlayer(1, "Downhill"), OnPlayer(2, "Guard Rail"), OnPlayer(3, "Five Hairpins")]);
            vm.SelectedSidebarItem = vm.DeviceItems.First();
            vm.RefreshView();
            vm.UpdateData();
            UxSession.Settle();

            var menu = SelectRowsAndOpenMenu(window, 0, 2);
            Pick(menu, "Sync to Library", "Music");
            WaitUntil(() => vm.StatusBar.MainStatus?.StartsWith("Synced 3 of", StringComparison.Ordinal) == true, "the sync to finish");

            return (Status: vm.StatusBar.MainStatus, InLibrary: FilesUnder(Path.Combine(_session.Root, "library")));
        });

        Assert.Equal(["Night Drive/Akina Pass/01 - Downhill.mp3", "Night Drive/Akina Pass/02 - Guard Rail.mp3", "Night Drive/Akina Pass/03 - Five Hairpins.mp3"], result.InLibrary);
        Assert.Equal("Synced 3 of 3 tracks to your library.", result.Status);
    }
}
