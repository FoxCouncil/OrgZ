// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OrgZ.ViewModels;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// The Erase command names the player it erases. Each test puts a player's own
/// <c>rockbox-info.txt</c> on a folder, identifies it the way a connect does, right-clicks
/// its row in the sidebar of the real main window, and reads the menu and the dialog.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class DeviceMenuTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    /// <summary>A player on a folder of the session, with the file Rockbox itself writes, and one track.</summary>
    private ConnectedDevice Player(DeviceType type, string target)
    {
        var mount = Path.Combine(_session.Root, "player-" + target);
        Directory.CreateDirectory(Path.Combine(mount, ".rockbox"));
        File.WriteAllText(Path.Combine(mount, ".rockbox", "rockbox-info.txt"), $"Target: {target}\nTarget id: 66\nTarget define: SOME_TARGET\nMemory: 8\nCPU: as3525v2\nManufacturer: test\nVersion: 3.15\nBinary: rockbox.sansa\n");
        Directory.CreateDirectory(Path.Combine(mount, "Music"));
        File.WriteAllText(Path.Combine(mount, "Music", "kept.mp3"), "a track");

        var device = new ConnectedDevice { MountPath = mount, DeviceType = type, Name = "PLAYER" };
        OrgZ.Services.DeviceFingerprint.PopulateRockboxVersion(mount, device);
        return device;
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

    private sealed record Shown(List<string> SettingsMenu, string? DialogTitle, string? DialogButtons, bool TrackKept);

    /// <summary>
    /// Connects the player, right-clicks its sidebar row, opens Settings, picks the Erase
    /// entry, reads the dialog that comes up and cancels it.
    /// </summary>
    private Task<Shown> EraseFromTheSidebarAsync(ConnectedDevice player) => _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
    {
        var vm = ((MainWindow)window).ViewModel;
        var connect = vm.ConnectDeviceForTests(player);
        WaitUntil(() => connect.IsCompleted, "the device to connect");

        var tree = window.GetVisualDescendants().OfType<TreeView>().First(t => t.Name == "DeviceTreeView");
        var row = tree.GetVisualDescendants().OfType<TreeViewItem>().First(i => i.DataContext is SidebarItem item && vm.DeviceForSidebarItem(item) == player);
        var point = row.TranslatePoint(new Point(40, 10), window) ?? throw new InvalidOperationException("The device row is not on screen");

        window.MouseDown(point, MouseButton.Right);
        window.MouseUp(point, MouseButton.Right);
        UxSession.Settle();

        var menu = row.ContextMenu ?? throw new InvalidOperationException("The device row has no right-click menu");
        Assert.True(menu.IsOpen, "The right-click did not open a menu");

        var settings = menu.Items.OfType<MenuItem>().First(i => i.Header as string == "Settings");
        settings.Open();
        UxSession.Settle();

        var entries = settings.Items.OfType<MenuItem>().Select(i => i.Header as string ?? "").ToList();
        var erase = settings.Items.OfType<MenuItem>().Last();

        ConfirmDialog? dialog = null;
        using (Window.WindowOpenedEvent.AddClassHandler<ConfirmDialog>((opened, _) => dialog = opened))
        {
            erase.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            settings.Close();
            menu.Close();
            WaitUntil(() => dialog is not null, "the confirm dialog");
        }

        var title = dialog!.Title;
        var buttons = string.Join(", ", dialog.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).Select(b => b.Content as string));

        var cancel = dialog.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Cancel");
        var onCancel = cancel.TranslatePoint(new Point(cancel.Bounds.Width / 2, cancel.Bounds.Height / 2), dialog) ?? throw new InvalidOperationException("Cancel is not on screen");
        dialog.MouseDown(onCancel, MouseButton.Left);
        dialog.MouseUp(onCancel, MouseButton.Left);
        WaitUntil(() => !dialog.IsVisible, "the confirm dialog to close");

        return new Shown(entries, title, buttons, File.Exists(Path.Combine(player.MountPath, "Music", "kept.mp3")));
    });

    [Fact]
    public async Task A_Rockbox_player_that_is_not_an_iPod_is_named_by_its_model()
    {
        var shown = await EraseFromTheSidebarAsync(Player(DeviceType.RockboxOther, "sansaclipplus"));

        Assert.Equal(["Rename…", "Refresh Device Info", "Sync Settings…", "Erase Sansa Clip+…"], shown.SettingsMenu);
        Assert.Equal("Erase Sansa Clip+", shown.DialogTitle);
        Assert.Equal("Erase, Cancel", shown.DialogButtons);
        Assert.True(shown.TrackKept, "Cancel erased the player");
    }

    [Fact]
    public async Task An_iPod_that_runs_Rockbox_is_named_iPod()
    {
        var shown = await EraseFromTheSidebarAsync(Player(DeviceType.RockboxIPod, "ipodvideo"));

        Assert.Equal(["Rename…", "Refresh Device Info", "Sync Settings…", "Erase iPod…"], shown.SettingsMenu);
        Assert.Equal("Erase iPod", shown.DialogTitle);
    }

    [Fact]
    public async Task A_player_whose_model_is_not_known_is_named_Device()
    {
        var shown = await EraseFromTheSidebarAsync(Player(DeviceType.RockboxOther, "aplayernobodylisted"));

        Assert.Equal(["Rename…", "Refresh Device Info", "Sync Settings…", "Erase Device…"], shown.SettingsMenu);
        Assert.Equal("Erase Device", shown.DialogTitle);
    }

    // ── What a command is offered on ──────────────────────────

    private static DataGrid MainGrid(Window window) => window.GetVisualDescendants().OfType<DataGrid>().First(g => g.IsEffectivelyVisible && g.Name == "MediaDataGrid");

    /// <summary>Shows the device's view, waits for its rows and right-clicks the first. Returns the menu's entries.</summary>
    private static List<string> RowMenu(Window window, MainWindowViewModel vm, int rows)
    {
        vm.SelectedSidebarItem = vm.DeviceItems.First();
        vm.RefreshView();
        vm.UpdateData();
        WaitUntil(() => MainGrid(window).GetVisualDescendants().OfType<DataGridRow>().Count(r => r.IsEffectivelyVisible) >= rows, $"{rows} rows of the device");

        var row = MainGrid(window).GetVisualDescendants().OfType<DataGridRow>().First(r => r.Index == 0);
        var point = row.TranslatePoint(new Point(120, row.Bounds.Height / 2), window) ?? throw new InvalidOperationException("The row is not on screen");
        window.MouseDown(point, MouseButton.Right);
        window.MouseUp(point, MouseButton.Right);
        UxSession.Settle();

        var menu = MainGrid(window).ContextMenu ?? throw new InvalidOperationException("The grid has no right-click menu");
        Assert.True(menu.IsOpen, "The right-click did not open a menu");
        var entries = menu.Items.OfType<MenuItem>().Select(i => i.Header as string ?? "").ToList();
        menu.Close();
        UxSession.Settle();
        return entries;
    }

    /// <summary>The entries of the device's sidebar menu, those under Settings included.</summary>
    private static List<string> SettingsMenu(Window window, MainWindowViewModel vm, ConnectedDevice device)
    {
        var tree = window.GetVisualDescendants().OfType<TreeView>().First(t => t.Name == "DeviceTreeView");
        var row = tree.GetVisualDescendants().OfType<TreeViewItem>().First(i => i.DataContext is SidebarItem item && vm.DeviceForSidebarItem(item) == device);
        var point = row.TranslatePoint(new Point(40, 10), window) ?? throw new InvalidOperationException("The device row is not on screen");
        window.MouseDown(point, MouseButton.Right);
        window.MouseUp(point, MouseButton.Right);
        UxSession.Settle();

        var menu = row.ContextMenu ?? throw new InvalidOperationException("The device row has no right-click menu");
        var settings = menu.Items.OfType<MenuItem>().First(i => i.Header as string == "Settings");
        settings.Open();
        UxSession.Settle();
        var entries = menu.Items.OfType<MenuItem>().Select(i => i.Header as string ?? "").Where(header => header != "Settings").ToList();
        entries.AddRange(settings.Items.OfType<MenuItem>().Select(i => "Settings > " + (i.Header as string ?? "")));
        settings.Close();
        menu.Close();
        UxSession.Settle();
        return entries;
    }

    /// <summary>
    /// An iPod that OrgZ reads but cannot write: a real database, opened as a generation with no
    /// writer. Its tracks show; Sync, Erase and Remove are not offered, because none can work.
    /// </summary>
    [Fact]
    public async Task An_iPod_that_cannot_be_written_shows_its_tracks_and_offers_no_Erase_and_no_Remove()
    {
        var mount = Path.Combine(_session.Root, "ipod");
        var sources = Path.Combine(_session.Root, "sources");
        Directory.CreateDirectory(sources);

        var writable = IPodDeviceConformanceTests.NewBinaryIPod(mount, "Video 5.5G", null);
        await writable.AddTrackAsync(IPodDeviceConformanceTests.LibraryTrack(sources, "Downhill"), ffmpegPath: "ffmpeg-not-installed");
        await writable.AddTrackAsync(IPodDeviceConformanceTests.LibraryTrack(sources, "Guard Rail"), ffmpegPath: "ffmpeg-not-installed");

        var device = new ConnectedDevice { MountPath = mount, DeviceType = DeviceType.StockIPod, Name = "POD", IpodGeneration = "Nano 7G" };

        var shown = await _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
        {
            var vm = ((MainWindow)window).ViewModel;
            var connect = vm.ConnectDeviceForTests(device);
            WaitUntil(() => connect.IsCompleted, "the device to connect");

            var rowMenu = RowMenu(window, vm, rows: 2);
            var titles = MainGrid(window).GetVisualDescendants().OfType<DataGridRow>().Where(r => r.IsEffectivelyVisible).Select(r => ((MediaItem)r.DataContext!).Title).Order(StringComparer.Ordinal).ToList();
            return (Titles: titles, RowMenu: rowMenu, Settings: SettingsMenu(window, vm, device));
        });

        Assert.Equal(["Downhill", "Guard Rail"], shown.Titles);
        Assert.Contains("Sync to Library", shown.RowMenu);
        Assert.DoesNotContain(shown.RowMenu, entry => entry.StartsWith("Remove from", StringComparison.Ordinal));
        Assert.Equal(["Eject", "Settings > Rename…", "Settings > Refresh Device Info"], shown.Settings);
    }

    /// <summary>A track that is on the player, put in the view the way a finished scan puts it.</summary>
    private static MediaItem OnPlayer(ConnectedDevice player, string title)
    {
        var path = Path.Combine(player.MountPath, "Music", title + ".mp3");
        File.WriteAllText(path, "player " + title);
        return new MediaItem
        {
            Id = path,
            Kind = MediaKind.Music,
            Source = $"device:{player.MountPath}",
            Title = title,
            Artist = "Night Drive",
            Duration = TimeSpan.FromMinutes(4),
            FilePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".mp3",
            FileSize = new FileInfo(path).Length,
            IsAnalyzed = true,
        };
    }

    [Theory]
    [InlineData(DeviceType.RockboxOther, "sansaclipplus", "Remove from Sansa Clip+")]
    [InlineData(DeviceType.RockboxIPod, "ipodvideo", "Remove from iPod")]
    [InlineData(DeviceType.RockboxOther, "aplayernobodylisted", "Remove from Device")]
    public async Task The_row_menu_names_the_player_a_track_is_removed_from(DeviceType type, string target, string expected)
    {
        var player = Player(type, target);

        var rowMenu = await _session.WithWindowAsync(() => new MainWindow(screenshotMode: true), window =>
        {
            var vm = ((MainWindow)window).ViewModel;
            var connect = vm.ConnectDeviceForTests(player);
            WaitUntil(() => connect.IsCompleted, "the device to connect");

            vm.SetItems([OnPlayer(player, "Downhill"), OnPlayer(player, "Guard Rail")]);
            return RowMenu(window, vm, rows: 2);
        });

        Assert.Contains(expected, rowMenu);
    }

    /// <summary>The model reaches the device's header line the way an iPod's does.</summary>
    [Fact]
    public void The_model_of_a_Rockbox_player_is_in_its_header_line()
    {
        var player = Player(DeviceType.RockboxOther, "iriverh120");

        Assert.Equal("PLAYER (iriver H120)", player.DisplayName);
        Assert.Equal("Rockbox 3.15", player.FirmwareVersion);
    }
}
