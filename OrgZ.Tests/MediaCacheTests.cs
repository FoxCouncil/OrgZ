// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using static OrgZ.Tests.TestHelpers;

namespace OrgZ.Tests;

/// <summary>
/// MediaCache tests use a fresh temp DB file per test class instance.
/// xUnit creates one instance per test method, so each test gets an isolated DB.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public class MediaCacheTests : IDisposable
{
    private readonly string _tempDbPath;

    public MediaCacheTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"orgz-test-{Guid.NewGuid():N}.db");
        MediaCache.OverrideCachePath(_tempDbPath);
        LibrarySchema.EnsureCreated();
    }

    public void Dispose()
    {
        // Restore default before deleting so subsequent tests don't accidentally hit a missing path
        MediaCache.OverrideCachePath(null);

        TestTemp.Delete(_tempDbPath);
    }

    /// <summary>
    /// PlaylistTracks has a FK on Media(Id), so a Media row must exist before we can reference its Id.
    /// This helper inserts minimal music rows so the FK is satisfied.
    /// </summary>
    private static void SeedMedia(params string[] ids)
    {
        foreach (var id in ids)
        {
            MediaCache.UpsertMusic(Music(id, title: $"Title {id}"));
        }
    }

    // -- Playlist CRUD --

    [Fact]
    public void CreatePlaylist_ReturnsAutoIncrementId()
    {
        var id1 = PlaylistStore.CreatePlaylist("Chill");
        var id2 = PlaylistStore.CreatePlaylist("Workout");

        Assert.True(id1 > 0);
        Assert.True(id2 > id1);
    }

    [Fact]
    public void CreatePlaylist_PersistsAndMovesTheVirtualFolder()
    {
        var rooted = PlaylistStore.CreatePlaylist("Rooted");
        var nested = PlaylistStore.CreatePlaylist("Nested", folder: "Road Trips/2026");

        var byId = PlaylistStore.LoadAllPlaylists().ToDictionary(p => p.Id);
        Assert.Equal(string.Empty, byId[rooted].Folder);
        Assert.Equal("Road Trips/2026", byId[nested].Folder);

        PlaylistStore.SetPlaylistFolder(nested, string.Empty);
        PlaylistStore.SetPlaylistFolder(rooted, "Chill");

        byId = PlaylistStore.LoadAllPlaylists().ToDictionary(p => p.Id);
        Assert.Equal(string.Empty, byId[nested].Folder);
        Assert.Equal("Chill", byId[rooted].Folder);
    }

    [Fact]
    public void LoadAllPlaylists_ReturnsAllOrderedByName()
    {
        PlaylistStore.CreatePlaylist("Zeta");
        PlaylistStore.CreatePlaylist("Alpha");
        PlaylistStore.CreatePlaylist("Mike");

        var all = PlaylistStore.LoadAllPlaylists();

        Assert.Equal(3, all.Count);
        Assert.Equal("Alpha", all[0].Name);
        Assert.Equal("Mike", all[1].Name);
        Assert.Equal("Zeta", all[2].Name);
    }

    [Fact]
    public void RenamePlaylist_UpdatesName()
    {
        var id = PlaylistStore.CreatePlaylist("Old Name");
        PlaylistStore.RenamePlaylist(id, "New Name");

        var all = PlaylistStore.LoadAllPlaylists();
        var renamed = all.Single(p => p.Id == id);
        Assert.Equal("New Name", renamed.Name);
    }

    [Fact]
    public void DeletePlaylist_RemovesIt()
    {
        var keep = PlaylistStore.CreatePlaylist("Keep");
        var doomed = PlaylistStore.CreatePlaylist("Delete Me");

        PlaylistStore.DeletePlaylist(doomed);

        var all = PlaylistStore.LoadAllPlaylists();
        Assert.Single(all);
        Assert.Equal(keep, all[0].Id);
    }

    // -- Track membership --

    [Fact]
    public void AddTrackToPlaylist_AppendsWithIncreasingSortOrder()
    {
        SeedMedia("track-a", "track-b", "track-c");
        var id = PlaylistStore.CreatePlaylist("My List");
        PlaylistStore.AddTrackToPlaylist(id, "track-a");
        PlaylistStore.AddTrackToPlaylist(id, "track-b");
        PlaylistStore.AddTrackToPlaylist(id, "track-c");

        var ids = PlaylistStore.GetPlaylistTrackIds(id);

        Assert.Equal(3, ids.Count);
        Assert.Equal("track-a", ids[0]);
        Assert.Equal("track-b", ids[1]);
        Assert.Equal("track-c", ids[2]);
    }

    [Fact]
    public void AddTrackToPlaylist_DuplicateIsIgnored()
    {
        SeedMedia("track-a");
        var id = PlaylistStore.CreatePlaylist("My List");
        PlaylistStore.AddTrackToPlaylist(id, "track-a");
        PlaylistStore.AddTrackToPlaylist(id, "track-a"); // duplicate

        var ids = PlaylistStore.GetPlaylistTrackIds(id);
        Assert.Single(ids);
    }

    [Fact]
    public void RemoveTrackFromPlaylist_RemovesIt()
    {
        SeedMedia("track-a", "track-b", "track-c");
        var id = PlaylistStore.CreatePlaylist("My List");
        PlaylistStore.AddTrackToPlaylist(id, "track-a");
        PlaylistStore.AddTrackToPlaylist(id, "track-b");
        PlaylistStore.AddTrackToPlaylist(id, "track-c");

        PlaylistStore.RemoveTrackFromPlaylist(id, "track-b");

        var ids = PlaylistStore.GetPlaylistTrackIds(id);
        Assert.Equal(2, ids.Count);
        Assert.Equal("track-a", ids[0]);
        Assert.Equal("track-c", ids[1]);
    }

    [Fact]
    public void GetPlaylistTrackIds_EmptyPlaylist_ReturnsEmpty()
    {
        var id = PlaylistStore.CreatePlaylist("Empty");
        Assert.Empty(PlaylistStore.GetPlaylistTrackIds(id));
    }

    [Fact]
    public void GetPlaylistTrackIds_NonexistentPlaylist_ReturnsEmpty()
    {
        Assert.Empty(PlaylistStore.GetPlaylistTrackIds(99999));
    }

    // -- Reordering --

    [Fact]
    public void ReorderPlaylistTracks_PersistsNewOrder()
    {
        SeedMedia("a", "b", "c", "d");
        var id = PlaylistStore.CreatePlaylist("My List");
        PlaylistStore.AddTrackToPlaylist(id, "a");
        PlaylistStore.AddTrackToPlaylist(id, "b");
        PlaylistStore.AddTrackToPlaylist(id, "c");
        PlaylistStore.AddTrackToPlaylist(id, "d");

        // Reverse it
        PlaylistStore.ReorderPlaylistTracks(id, ["d", "c", "b", "a"]);

        var ids = PlaylistStore.GetPlaylistTrackIds(id);
        Assert.Equal(["d", "c", "b", "a"], ids);
    }

    [Fact]
    public void ReorderPlaylistTracks_PartialReorder()
    {
        SeedMedia("a", "b", "c");
        var id = PlaylistStore.CreatePlaylist("My List");
        PlaylistStore.AddTrackToPlaylist(id, "a");
        PlaylistStore.AddTrackToPlaylist(id, "b");
        PlaylistStore.AddTrackToPlaylist(id, "c");

        // Move "a" to position 2 (between b and c → result: b, a, c)
        PlaylistStore.ReorderPlaylistTracks(id, ["b", "a", "c"]);

        Assert.Equal(["b", "a", "c"], PlaylistStore.GetPlaylistTrackIds(id));
    }

    [Fact]
    public void ReorderPlaylistTracks_DoesNotAffectOtherPlaylists()
    {
        SeedMedia("x", "y");
        var p1 = PlaylistStore.CreatePlaylist("One");
        var p2 = PlaylistStore.CreatePlaylist("Two");

        PlaylistStore.AddTrackToPlaylist(p1, "x");
        PlaylistStore.AddTrackToPlaylist(p1, "y");
        PlaylistStore.AddTrackToPlaylist(p2, "x");
        PlaylistStore.AddTrackToPlaylist(p2, "y");

        PlaylistStore.ReorderPlaylistTracks(p1, ["y", "x"]);

        Assert.Equal(["y", "x"], PlaylistStore.GetPlaylistTrackIds(p1));
        Assert.Equal(["x", "y"], PlaylistStore.GetPlaylistTrackIds(p2));
    }

    // -- Cascade --

    [Fact]
    public void DeletePlaylist_CascadesPlaylistTracks()
    {
        SeedMedia("a", "b");
        var id = PlaylistStore.CreatePlaylist("Doomed");
        PlaylistStore.AddTrackToPlaylist(id, "a");
        PlaylistStore.AddTrackToPlaylist(id, "b");

        PlaylistStore.DeletePlaylist(id);

        // Track entries should be gone
        Assert.Empty(PlaylistStore.GetPlaylistTrackIds(id));
    }

    // -- Isolation --

    [Fact]
    public void TwoPlaylists_TracksAreIndependent()
    {
        SeedMedia("song-pop-1", "song-pop-2", "song-rock-1");
        var p1 = PlaylistStore.CreatePlaylist("Pop");
        var p2 = PlaylistStore.CreatePlaylist("Rock");

        PlaylistStore.AddTrackToPlaylist(p1, "song-pop-1");
        PlaylistStore.AddTrackToPlaylist(p1, "song-pop-2");
        PlaylistStore.AddTrackToPlaylist(p2, "song-rock-1");

        Assert.Equal(2, PlaylistStore.GetPlaylistTrackIds(p1).Count);
        Assert.Single(PlaylistStore.GetPlaylistTrackIds(p2));
    }

    // -- The row tick (IsIgnored) --
    // The old IgnoreMedia / RestoreMedia pair went with the Ignored view in 0.9.16; what
    // remains is SetIgnored, whose contract is that playlists are left ALONE.

    [Fact]
    public void SetIgnored_toggles_the_flag_and_leaves_playlists_alone()
    {
        SeedMedia("shared", "a");
        var p1 = PlaylistStore.CreatePlaylist("One");
        PlaylistStore.AddTrackToPlaylist(p1, "shared");
        PlaylistStore.AddTrackToPlaylist(p1, "a");

        MediaCache.SetIgnored("shared", true);

        Assert.True(MediaCache.LoadAll().Single(m => m.Id == "shared").IsIgnored);
        // Unticking a row must never cost the user their playlist membership - that was
        // exactly the old Ignore behaviour, and why it couldn't be allowed to linger.
        Assert.Contains("shared", PlaylistStore.GetPlaylistTrackIds(p1));
        Assert.Contains("a", PlaylistStore.GetPlaylistTrackIds(p1));

        MediaCache.SetIgnored("shared", false);
        Assert.False(MediaCache.LoadAll().Single(m => m.Id == "shared").IsIgnored);
    }

    [Fact]
    public void UpsertMusic_PreservesIsIgnoredOnConflict()
    {
        // Initial insert
        var item = Music("x", title: "Original Title");
        MediaCache.UpsertMusic(item);

        // User unticks the row
        MediaCache.SetIgnored("x", true);

        // Scanner re-sees the file and upserts with updated metadata (this mirrors a real rescan)
        var rescanned = Music("x", title: "New Title");
        MediaCache.UpsertMusic(rescanned);

        // IsIgnored should persist even though Title got updated
        var loaded = MediaCache.LoadAll().Single(m => m.Id == "x");
        Assert.True(loaded.IsIgnored);
        Assert.Equal("New Title", loaded.Title);
    }

    [Fact]
    public void UpsertMusic_PreservesPlayCountOnConflict()
    {
        var item = Music("x", title: "Original Title");
        MediaCache.UpsertMusic(item);

        // The user plays it twice
        MediaCache.IncrementPlayCount("x");
        MediaCache.IncrementPlayCount("x");

        // Scanner re-sees the file and upserts fresh metadata; its item carries PlayCount 0.
        // The count is the user's history - the rescan must not zero it.
        var rescanned = Music("x", title: "New Title");
        MediaCache.UpsertMusic(rescanned);

        var loaded = MediaCache.LoadAll().Single(m => m.Id == "x");
        Assert.Equal(2, loaded.PlayCount);
        Assert.Equal("New Title", loaded.Title);
    }

    [Fact]
    public void RemoveLibraryFiles_CleansPlaylistMemberships()
    {
        // The schema's ON DELETE CASCADE never fires (foreign_keys is off per connection),
        // so the delete path must clean memberships itself - ghosts used to pile up forever.
        SeedMedia("x");
        var p = PlaylistStore.CreatePlaylist("MyList");
        PlaylistStore.AddTrackToPlaylist(p, "x");

        MediaCache.RemoveLibraryFiles(["x"]);

        Assert.Empty(PlaylistStore.GetPlaylistTrackIds(p));
    }

}
