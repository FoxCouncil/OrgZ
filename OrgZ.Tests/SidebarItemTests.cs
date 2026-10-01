// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.ViewModels;

namespace OrgZ.Tests;

public class SidebarItemTests
{
    [Fact]
    public void Defaults_are_safe_empty_values()
    {
        var item = new SidebarItem();

        Assert.Equal(string.Empty, item.Name);
        Assert.Equal(string.Empty, item.Icon);
        Assert.Equal(string.Empty, item.Category);
        Assert.Equal(string.Empty, item.ViewConfigKey);
        Assert.False(item.IsEnabled);
        Assert.False(item.IsFavorites);
        Assert.False(item.IsPlaylistFolder);
        Assert.Null(item.Kind);
        Assert.Null(item.PlaylistId);
        Assert.Null(item.IconBitmap);
        Assert.False(item.HasIconBitmap);
        Assert.False(item.HasChildren);
        Assert.Empty(item.Children);
    }

    [Fact]
    public void Init_only_properties_are_set_via_object_initializer()
    {
        var item = new SidebarItem
        {
            Name = "Music",
            Icon = "fa-solid fa-music",
            Category = "LIBRARY",
            IsEnabled = true,
            Kind = MediaKind.Music,
            ViewConfigKey = "Music",
        };

        Assert.Equal("Music", item.Name);
        Assert.Equal("fa-solid fa-music", item.Icon);
        Assert.Equal("LIBRARY", item.Category);
        Assert.True(item.IsEnabled);
        Assert.Equal(MediaKind.Music, item.Kind);
        Assert.Equal("Music", item.ViewConfigKey);
    }

    [Fact]
    public void Playlist_folder_flags_are_independent()
    {
        var folder = new SidebarItem { IsPlaylistFolder = true, FolderPath = "Road Trips" };
        var favorites = new SidebarItem { IsFavorites = true };

        Assert.True(folder.IsPlaylistFolder);
        Assert.Equal("Road Trips", folder.FolderPath);
        Assert.False(folder.IsFavorites);

        Assert.True(favorites.IsFavorites);
        Assert.False(favorites.IsPlaylistFolder);
    }

    [Fact]
    public void PlaylistId_set_through_initializer()
    {
        var item = new SidebarItem { PlaylistId = 42 };
        Assert.Equal(42, item.PlaylistId);
    }

    [Fact]
    public void HasIconBitmap_false_when_bitmap_null()
    {
        Assert.False(new SidebarItem().HasIconBitmap);
    }

    // ===== Tree structure: Children + IsDeviceParent =====

    [Fact]
    public void Children_defaults_to_empty_collection()
    {
        var item = new SidebarItem();
        Assert.NotNull(item.Children);
        Assert.Empty(item.Children);
    }

    [Fact]
    public void HasChildren_false_for_leaf_items()
    {
        Assert.False(new SidebarItem().HasChildren);
    }

    [Fact]
    public void HasChildren_true_when_children_added()
    {
        var parent = new SidebarItem();
        Assert.False(parent.HasChildren);

        parent.Children.Add(new SidebarItem { Name = "Music" });
        Assert.True(parent.HasChildren);
    }

    [Fact]
    public void Children_can_be_populated_via_initializer()
    {
        var parent = new SidebarItem
        {
            Name = "FOXPOD",
            ViewConfigKey = "Device:/m/FOXPOD",
            Children =
            {
                new SidebarItem { Name = "Playlists", ViewConfigKey = "Device:/m/FOXPOD:Playlists" },
            },
        };

        Assert.Single(parent.Children);
        Assert.Equal("Playlists", parent.Children[0].Name);
        Assert.Equal("Device:/m/FOXPOD", parent.ViewConfigKey);
    }

    [Fact]
    public void Children_collection_mutates_HasChildren_observably()
    {
        // The collection is an ObservableCollection so TreeView sees live changes
        // when playlists are populated after initial connect.
        var parent = new SidebarItem();
        parent.Children.Add(new SidebarItem { Name = "Playlists" });
        parent.Children.Add(new SidebarItem { Name = "Settings" });
        parent.Children.RemoveAt(0);

        Assert.True(parent.HasChildren);
        Assert.Single(parent.Children);
        Assert.Equal("Settings", parent.Children[0].Name);
    }

    // ===== Playlist folder open/closed state =====

    [Fact]
    public void A_folder_starts_open()
    {
        Assert.True(new SidebarItem { IsPlaylistFolder = true, FolderPath = "Road Trips" }.IsExpanded);
    }

    [Fact]
    public void Closing_a_folder_remembers_it_and_opening_it_forgets_it()
    {
        var closed = MainWindowViewModel.WithFolderExpanded([], "Road Trips", expanded: false);
        Assert.Equal(["Road Trips"], closed);

        Assert.Empty(MainWindowViewModel.WithFolderExpanded(closed, "Road Trips", expanded: true));
    }

    [Fact]
    public void The_closed_folder_list_ignores_case_and_stray_slashes()
    {
        // Folder paths compare case-insensitively everywhere else, so "road trips" is the same folder.
        var closed = MainWindowViewModel.WithFolderExpanded(["Road Trips"], "road trips/", expanded: false);
        Assert.Equal(["Road Trips"], closed);

        Assert.Empty(MainWindowViewModel.WithFolderExpanded(closed, " ROAD TRIPS ", expanded: true));
    }

    [Fact]
    public void Closing_a_subfolder_leaves_its_parent_alone()
    {
        var closed = MainWindowViewModel.WithFolderExpanded(["Games"], "Games/Unreal", expanded: false);
        Assert.Equal(["Games", "Games/Unreal"], closed);

        Assert.Equal(["Games/Unreal"], MainWindowViewModel.WithFolderExpanded(closed, "Games", expanded: true));
    }

    // ===== Device rows open and close, remembered per iPod =====

    [Fact]
    public void A_device_row_is_remembered_by_the_iPod_not_the_drive_letter()
    {
        var onE = new ConnectedDevice { DeviceType = DeviceType.StockIPod, MountPath = "E:\\", Name = "foxPOD", FireWireGuid = "000A2700210D6089", Serial = "8K036WST9ZU" };
        var onF = new ConnectedDevice { DeviceType = DeviceType.StockIPod, MountPath = "F:\\", Name = "foxPOD", FireWireGuid = "000A2700210D6089" };
        Assert.Equal(MainWindowViewModel.DeviceCollapseKey(onE), MainWindowViewModel.DeviceCollapseKey(onF));

        // No GUID: the serial; neither: the name.
        Assert.Equal("8K036WST9ZU", MainWindowViewModel.DeviceCollapseKey(new ConnectedDevice { DeviceType = DeviceType.StockIPod, MountPath = "E:\\", Name = "foxPOD", Serial = "8K036WST9ZU" }));
        Assert.Equal("Sansa", MainWindowViewModel.DeviceCollapseKey(new ConnectedDevice { DeviceType = DeviceType.StockIPod, MountPath = "G:\\", Name = "Sansa" }));
    }

    [Fact]
    public void Closing_a_device_remembers_it_and_opening_it_forgets_it()
    {
        var closed = MainWindowViewModel.WithDeviceExpanded(["OTHER"], "000A2700210D6089", expanded: false);
        Assert.Equal(["000A2700210D6089", "OTHER"], closed);

        Assert.Equal(["OTHER"], MainWindowViewModel.WithDeviceExpanded(closed, "000a2700210d6089", expanded: true));
    }

    [Fact]
    public void A_device_row_starts_open_and_has_no_arrow_unless_given_one()
    {
        var row = new SidebarItem();
        Assert.True(row.IsExpanded);
        Assert.False(row.IsCollapsible);
    }
}
