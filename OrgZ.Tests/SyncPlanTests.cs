// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Tests;

/// <summary>
/// The per-iPod sync plan: its identity keying (the stable device id a plan is saved under) and the
/// "configured vs never-configured vs deliberately-empty" distinction the unified Sync gesture
/// keys off. The Settings-backed persistence round-trip is exercised by the live app, not CI.
/// </summary>
public class SyncPlanTests
{
    [Fact]
    public void Identity_key_prefers_the_firewire_guid()
    {
        var dev = new ConnectedDevice { MountPath = @"E:\", DeviceType = DeviceType.StockIPod, FireWireGuid = "000A2700DEADBEEF", Serial = "SER123" };
        Assert.Equal("guid:000A2700DEADBEEF", SyncPlanStore.KeyFor(dev));
    }

    [Fact]
    public void Identity_key_falls_back_to_serial_then_mount()
    {
        Assert.Equal("serial:SER123",
            SyncPlanStore.KeyFor(new ConnectedDevice { MountPath = @"E:\", DeviceType = DeviceType.StockIPod, Serial = "SER123" }));
        Assert.Equal(@"mount:E:\",
            SyncPlanStore.KeyFor(new ConnectedDevice { MountPath = @"E:\", DeviceType = DeviceType.StockIPod }));
    }

    [Fact]
    public void Two_devices_never_share_a_plan_key()
    {
        var a = new ConnectedDevice { MountPath = @"E:\", DeviceType = DeviceType.StockIPod, FireWireGuid = "AAAA" };
        var b = new ConnectedDevice { MountPath = @"E:\", DeviceType = DeviceType.StockIPod, FireWireGuid = "BBBB" };   // same reused drive letter
        Assert.NotEqual(SyncPlanStore.KeyFor(a), SyncPlanStore.KeyFor(b));
    }

    [Theory]
    [InlineData(false, false, false, 0, false)]   // saved-but-empty: a real "sync nothing"
    [InlineData(true, false, false, 0, true)]
    [InlineData(false, true, false, 0, true)]
    [InlineData(false, false, true, 0, true)]
    [InlineData(false, false, false, 1, true)]
    public void SyncsAnything_reflects_the_selection(bool pod, bool book, bool fav, int playlistCount, bool expected)
    {
        // AllPlaylists off: this is the "saved, and deliberately empty" case, which only exists
        // when the user unticked everything - a plan that has never been edited syncs all playlists.
        var plan = new SyncPlan
        {
            Podcasts = pod,
            Audiobooks = book,
            Favorites = fav,
            AllPlaylists = false,
            PlaylistIds = Enumerable.Range(1, playlistCount).ToList(),
        };
        Assert.Equal(expected, plan.SyncsAnything);
    }

    [Fact]
    public void Music_is_the_master_switch_over_favorites_and_playlists()
    {
        // Ticked, Music means all of the music - the finer choices underneath are ignored.
        var music = new SyncPlan { EntireLibrary = true, Favorites = false, AllPlaylists = false, PlaylistIds = [7] };
        Assert.True(music.SyncsFavorites);
        Assert.True(music.SyncsAllPlaylists);

        // Unticked, they decide.
        var chosen = new SyncPlan { EntireLibrary = false, Favorites = true, AllPlaylists = false, PlaylistIds = [7] };
        Assert.True(chosen.SyncsFavorites);
        Assert.False(chosen.SyncsAllPlaylists);

        var nothing = new SyncPlan { EntireLibrary = false, Favorites = false, AllPlaylists = false };
        Assert.False(nothing.SyncsFavorites);
        Assert.False(nothing.SyncsAllPlaylists);
        Assert.False(nothing.SyncsAnything);
    }

    [Fact]
    public void A_plan_saved_before_all_playlists_existed_still_syncs_every_playlist()
    {
        // The bug this fixes: a plan stored ten ids, and every playlist made afterwards was
        // silently skipped. Deserialising an old plan leaves AllPlaylists at its default.
        var old = new SyncPlan { PlaylistIds = [23, 24, 25] };
        Assert.True(old.AllPlaylists);
        Assert.True(old.SyncsAllPlaylists);
    }

    [Fact]
    public void Entire_library_alone_counts_as_syncing_something()
    {
        Assert.True(new SyncPlan { EntireLibrary = true }.SyncsAnything);
        Assert.False(new SyncPlan().EntireLibrary);   // old saved plans deserialize to off
    }

    [Fact]
    public void A_plan_saved_with_the_old_add_only_setting_still_loads()
    {
        // Plans saved before Sync always mirrored carry "Automatic". It must be ignored, not break loading
        // every saved plan (which would quietly reset every device's choices).
        const string saved = """{"EntireLibrary":false,"Favorites":true,"AllPlaylists":false,"PlaylistIds":[3,7],"Automatic":false}""";

        var plan = System.Text.Json.JsonSerializer.Deserialize<SyncPlan>(saved);

        Assert.NotNull(plan);
        Assert.True(plan!.Favorites);
        Assert.Equal([3, 7], plan.PlaylistIds);
    }
}
