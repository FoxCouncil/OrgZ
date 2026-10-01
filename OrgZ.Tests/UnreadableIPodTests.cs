// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.ViewModels;

namespace OrgZ.Tests;

/// <summary>
/// A flash-modded iPod sometimes starts up with a disk that won't read: the wrong capacity, a medium error
/// on every block. It is shown - empty, with a warning where the tracks would be - and nothing is read from
/// or written to it, because a write in that state lands in the wrong place.
/// </summary>
public class UnreadableIPodTests : IDisposable
{
    private readonly string _mount = Path.Combine(Path.GetTempPath(), $"orgz-unreadable-{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;

    public UnreadableIPodTests()
    {
        Directory.CreateDirectory(_mount);
    }

    public void Dispose()
    {
        try { Directory.Delete(_mount, true); } catch { }
    }

    private ConnectedDevice Unreadable() => new()
    {
        MountPath = _mount,
        DeviceType = DeviceType.StockIPod,
        Name = "iPod",
        IsUnreadable = true,
    };

    [Fact]
    public void An_unreadable_iPod_can_do_nothing()
    {
        var ipod = IPodDevice.For(Unreadable());

        Assert.IsType<UnreadableIPod>(ipod);
        Assert.False(ipod.SupportsTrackAdd);
        Assert.False(ipod.SupportsDatabaseWrite);
        Assert.False(ipod.SupportsPlaylists);
        Assert.False(ipod.SupportsPodcasts);
        Assert.False(ipod.SupportsAudiobooks);
        Assert.False(ipod.SupportsArtwork);
        Assert.False(ipod.HasKindSubViews);
    }

    [Fact]
    public async Task Its_library_reads_as_empty_without_touching_the_disk()
    {
        var library = await IPodDevice.For(Unreadable()).ReadLibraryAsync();

        Assert.Empty(library.Tracks);
        Assert.Empty(library.Playlists);
    }

    [Fact]
    public void Connecting_it_sets_nothing_up_on_the_disk()
    {
        // A readable blank iPod gets an iPod_Control folder and an empty database on connect. An unreadable
        // one must get nothing - that write is exactly what lands in the wrong place.
        using var svc = new DeviceDetectionService();
        var connected = new List<ConnectedDevice>();
        svc.DeviceConnected += connected.Add;

        svc.RegisterIdentifiedDevice(Unreadable());

        var device = Assert.Single(connected);
        Assert.True(device.IsUnreadable);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_mount));
    }

    [Fact]
    public void Its_view_shows_the_warning_where_the_tracks_would_be()
    {
        var view = new SidebarItem { ViewConfigKey = $"Device:{_mount}", IsUnreadableDevice = true };

        Assert.Equal(MainWindowViewModel.UnreadableIPodMessage, MainWindowViewModel.DescribeEmptyView(view));
        Assert.Contains("appears to be corrupted", MainWindowViewModel.UnreadableIPodMessage);
    }

    [Fact]
    public void A_readable_device_view_keeps_its_usual_empty_line()
    {
        var view = new SidebarItem { ViewConfigKey = $"Device:{_mount}" };

        Assert.NotEqual(MainWindowViewModel.UnreadableIPodMessage, MainWindowViewModel.DescribeEmptyView(view));
    }
}
