// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using static OrgZ.Tests.TestHelpers;

namespace OrgZ.Tests;

public class ListViewConfigTests
{
    // -- Music view --

    [Fact]
    public void MusicConfig_BaseFilter_AcceptsMusicOnly()
    {
        var config = ListViewConfigs.Get("Music")!;

        Assert.True(config.BaseFilter(Music("a")));
        Assert.False(config.BaseFilter(Radio("b")));
    }

    [Fact]
    public void MusicConfig_SearchFilter_MatchesAcrossFields()
    {
        var config = ListViewConfigs.Get("Music")!;
        var item = Music("id1", title: "Beatles - Hey Jude", artist: "The Beatles", album: "Let It Be", fileName: "hey_jude.mp3", year: 1968);

        Assert.True(config.SearchFilter(item, "Beatles"));
        Assert.True(config.SearchFilter(item, "beatles")); // case-insensitive
        Assert.True(config.SearchFilter(item, "Let It Be"));
        Assert.True(config.SearchFilter(item, "hey_jude"));
        Assert.True(config.SearchFilter(item, "1968"));
        Assert.False(config.SearchFilter(item, "Stones"));
    }

    // -- Radio view --

    [Fact]
    public void RadioConfig_BaseFilter_AcceptsRadioOnly()
    {
        var config = ListViewConfigs.Get("Radio")!;

        Assert.True(config.BaseFilter(Radio("a")));
        Assert.False(config.BaseFilter(Music("b")));
    }

    [Fact]
    public void RadioConfig_SearchFilter_MatchesTitleTagsCountry()
    {
        var config = ListViewConfigs.Get("Radio")!;
        var item = Radio("id1", title: "BBC Radio 1", country: "United Kingdom", tags: "pop,rock,top40");

        Assert.True(config.SearchFilter(item, "BBC"));
        Assert.True(config.SearchFilter(item, "United"));
        Assert.True(config.SearchFilter(item, "rock"));
        Assert.False(config.SearchFilter(item, "country"));
    }

    [Fact]
    public void RadioConfig_ShowsRadioFilterPanel()
    {
        Assert.True(ListViewConfigs.Get("Radio")!.ShowRadioFilterPanel);
    }

    [Fact]
    public void RadioConfig_GroupsByTags()
    {
        Assert.Equal("Tags", ListViewConfigs.Get("Radio")!.GroupByPath);
    }

    [Fact]
    public void MusicConfig_HasNoGroupByPath()
    {
        Assert.Null(ListViewConfigs.Get("Music")!.GroupByPath);
    }

    [Fact]
    public void DevicePodcastConfig_GroupsByShow()
    {
        // The device Podcasts view groups episodes by show (Album). It shares the one media grid
        // with every other view now - grouping is decided by GroupByPath alone, not by which grid
        // a config routes to.
        var config = ListViewConfigs.BuildDeviceKindConfig(@"E:\", MediaKind.Podcast);
        Assert.Equal("Album", config.GroupByPath);
        Assert.Equal(ViewHost.Grid, config.Host);
    }

    [Fact]
    public void DeviceAudiobookConfig_IsFlat()
    {
        // Audiobooks reuse the flat device-music layout - no grouping.
        var config = ListViewConfigs.BuildDeviceKindConfig(@"E:\", MediaKind.Audiobook);
        Assert.Null(config.GroupByPath);
        Assert.Equal(ViewHost.Grid, config.Host);
    }

    [Fact]
    public void HostRouting_OnlyThePanelsOptOutOfTheSharedGrid()
    {
        // Radio is grouped and Music is flat, but both are the same host now. Only Podcasts and
        // Audiobooks - which are whole UserControls, not lists - route anywhere else.
        Assert.Equal(ViewHost.Grid, ListViewConfigs.Get("Radio")!.Host);
        Assert.Equal(ViewHost.Grid, ListViewConfigs.Get("Music")!.Host);
        Assert.Equal(ViewHost.PodcastsPanel, ListViewConfigs.Get("Podcasts")!.Host);
        Assert.Equal("Tags", ListViewConfigs.Get("Radio")!.GroupByPath);
        Assert.Null(ListViewConfigs.Get("Music")!.GroupByPath);
    }

    // -- Favorites view --

    [Fact]
    public void FavoritesConfig_BaseFilter_AcceptsFavoritesOnly()
    {
        var config = ListViewConfigs.Get("Favorites")!;

        Assert.True(config.BaseFilter(Music("a", isFavorite: true)));
        Assert.True(config.BaseFilter(Radio("b", isFavorite: true)));
        Assert.False(config.BaseFilter(Music("c", isFavorite: false)));
        Assert.False(config.BaseFilter(Radio("d", isFavorite: false)));
    }

    // -- Playlist view (the most complex one) --

    [Fact]
    public void BuildPlaylistConfig_BaseFilter_OnlyMatchesIdsInPlaylist()
    {
        var config = ListViewConfigs.BuildPlaylistConfig(42, ["a", "b", "c"]);

        Assert.True(config.BaseFilter(Music("a")));
        Assert.True(config.BaseFilter(Music("b")));
        Assert.False(config.BaseFilter(Music("d")));
    }

    [Fact]
    public void BuildPlaylistConfig_PlaylistIdIsExposed()
    {
        var config = ListViewConfigs.BuildPlaylistConfig(42, ["a"]);
        Assert.Equal(42, config.PlaylistId);
    }

    [Fact]
    public void BuildPlaylistConfig_Sorter_PreservesOrderingOfTrackIds()
    {
        // Items in arbitrary order
        var allItems = new List<MediaItem>
        {
            Music("c", title: "C track"),
            Music("a", title: "A track"),
            Music("b", title: "B track"),
            Music("d", title: "D track"), // not in playlist
        };

        var config = ListViewConfigs.BuildPlaylistConfig(1, ["b", "a", "c"]);

        // BaseFilter, then number rows in the list's own order, then Sorter - mimics ApplyFilter
        var filtered = Numbered(config, allItems.Where(config.BaseFilter));
        var sorted = config.Sorter!(filtered).ToList();

        Assert.Equal(3, sorted.Count);
        Assert.Equal("b", sorted[0].Id);
        Assert.Equal("a", sorted[1].Id);
        Assert.Equal("c", sorted[2].Id);
        Assert.Equal([1, 2, 3], sorted.Select(i => i.PlaylistPosition));
    }

    /// <summary>What ApplyFilter does before sorting: number the rows in the view's own order.</summary>
    private static List<MediaItem> Numbered(ListViewConfig config, IEnumerable<MediaItem> inView)
    {
        var list = inView.ToList();
        int n = 1;
        foreach (var item in config.OwnOrder!(list))
        {
            item.PlaylistPosition = n++;
        }
        return list;
    }

    [Fact]
    public void Music_is_numbered_newest_first()
    {
        var older = Music("old", title: "Old");
        older.DateAdded = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var newer = Music("new", title: "New");
        newer.DateAdded = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        var config = ListViewConfigs.Get("Music")!;

        var shown = config.Sorter!(Numbered(config, [older, newer])).ToList();

        Assert.Equal(["new", "old"], shown.Select(i => i.Id));
        Assert.Equal(1, newer.PlaylistPosition);
        Assert.Equal(2, older.PlaylistPosition);
    }

    [Theory]
    [InlineData("Music")]
    [InlineData("Favorites")]
    public void The_library_views_number_rows_in_the_play_column(string viewKey)
    {
        var play = ListViewConfigs.Get(viewKey)!.Columns.Single(c => c.Type == ColumnType.PlayIndicator);

        Assert.True(play.NumbersRows);
        Assert.True(play.CanUserSort);
        Assert.Equal(nameof(MediaItem.PlaylistPosition), play.SortPath);
        Assert.Equal("", play.Header);
    }

    [Fact]
    public void A_playlist_numbers_rows_in_the_play_column_and_has_no_separate_number_column()
    {
        var config = ListViewConfigs.BuildPlaylistConfig(1, ["a", "b"]);

        Assert.True(config.Columns.Single(c => c.Type == ColumnType.PlayIndicator).NumbersRows);
        Assert.DoesNotContain(config.Columns, c => c.BindingPath == nameof(MediaItem.PlaylistPosition));
    }

    [Fact]
    public void Views_without_an_order_of_their_own_do_not_number_rows()
    {
        foreach (var key in new[] { "Radio", "CdAudio", "BadFormat" })
        {
            var config = ListViewConfigs.Get(key)!;
            Assert.Null(config.OwnOrder);
            Assert.DoesNotContain(config.Columns, c => c.NumbersRows);
        }
    }

    [Fact]
    public void BuildPlaylistConfig_Sorter_HandlesEmptyOrder()
    {
        var config = ListViewConfigs.BuildPlaylistConfig(1, []);
        var result = config.Sorter!(new List<MediaItem>()).ToList();
        Assert.Empty(result);
    }

    [Fact]
    public void BuildPlaylistConfig_RegisterAndRetrieve()
    {
        var key = "Playlist:9999";
        var config = ListViewConfigs.BuildPlaylistConfig(9999, ["x"]);
        ListViewConfigs.Register(key, config);

        var retrieved = ListViewConfigs.Get(key);

        Assert.NotNull(retrieved);
        Assert.Equal(9999, retrieved!.PlaylistId);

        // Cleanup so we don't poison other tests
        ListViewConfigs.Remove(key);
    }

    [Fact]
    public void Get_UnknownKey_ReturnsNull()
    {
        Assert.Null(ListViewConfigs.Get("not-a-real-view"));
        Assert.Null(ListViewConfigs.Get(null));
    }

    // -- The iTunes row tick (replaced the Ignored view) --

    [Fact]
    public void IgnoredView_IsGone()
    {
        // Its job is now the per-row checkbox: unticked tracks stay visible and
        // skippable rather than vanishing into a separate view.
        Assert.Null(ListViewConfigs.Get("Ignored"));
    }

    [Fact]
    public void The_row_tick_uses_the_centred_small_column_type()
    {
        // Not ColumnType.CheckBox - that renders a full-size box hard left, which
        // reads as a form control instead of a row marker.
        var tick = ListViewConfigs.Get("Music")!.Columns.Single(c => c.BindingPath == "IsChecked");

        Assert.Equal(ColumnType.RowCheck, tick.Type);
        Assert.False(tick.CanUserSort);
        Assert.False(tick.CanUserResize);
        Assert.False(tick.CanUserReorder);
    }

    [Fact]
    public void Library_views_carry_the_checked_column()
    {
        foreach (var key in new[] { "Music", "Favorites" })
        {
            var config = ListViewConfigs.Get(key)!;
            Assert.True(config.ShowCheckedColumn, $"{key} should show the tick");
            Assert.Contains(config.Columns, c => c.BindingPath == "IsChecked");
        }

        var playlist = ListViewConfigs.BuildPlaylistConfig(1, ["a"]);
        Assert.True(playlist.ShowCheckedColumn);
        Assert.Contains(playlist.Columns, c => c.BindingPath == "IsChecked");
    }

    [Fact]
    public void Device_and_share_views_do_not_offer_the_tick()
    {
        // Their contents aren't ours to include or exclude from OUR playback and sync.
        var device = ListViewConfigs.BuildDeviceConfig(@"E:\");
        var share = ListViewConfigs.BuildShareConfig("192.168.1.50:7391");

        Assert.False(device.ShowCheckedColumn);
        Assert.DoesNotContain(device.Columns, c => c.BindingPath == "IsChecked");
        Assert.False(share.ShowCheckedColumn);
        Assert.DoesNotContain(share.Columns, c => c.BindingPath == "IsChecked");
    }

    [Fact]
    public void Unticked_tracks_are_still_listed_by_library_views()
    {
        // The whole point of replacing the Ignored view: they stay where you can see
        // (and re-tick) them.
        var music = ListViewConfigs.Get("Music")!;
        var unticked = new MediaItem { Id = "a", Kind = MediaKind.Music, IsChecked = false };

        Assert.True(music.BaseFilter(unticked));
    }

    // -- Bad Format view --

    [Fact]
    public void BadFormatConfig_Exists()
    {
        Assert.NotNull(ListViewConfigs.Get("BadFormat"));
    }

    [Fact]
    public void BadFormatConfig_BaseFilter_AcceptsOnlyMusicWithIssues()
    {
        var config = ListViewConfigs.Get("BadFormat")!;

        // Clean track - should be excluded
        var clean = new MediaItem
        {
            Id = "a", Kind = MediaKind.Music,
            Title = "Song", Artist = "Artist", Year = 2020,
            HasAlbumArt = true, Extension = ".flac"
        };
        Assert.False(config.BaseFilter(clean));

        // Track with missing year - should be included
        var noYear = new MediaItem
        {
            Id = "b", Kind = MediaKind.Music,
            Title = "Song", Artist = "Artist",
            HasAlbumArt = true, Extension = ".flac"
        };
        Assert.True(config.BaseFilter(noYear));

        // Radio item - should be excluded
        var radio = new MediaItem { Id = "c", Kind = MediaKind.Radio };
        Assert.False(config.BaseFilter(radio));
    }

    [Fact]
    public void BadFormatConfig_SearchFilter_MatchesReasonColumn()
    {
        var config = ListViewConfigs.Get("BadFormat")!;
        var item = new MediaItem
        {
            Id = "x", Kind = MediaKind.Music,
            Title = "Song", Extension = ".mp3",
            HasAlbumArt = true, Artist = "Artist", Year = 2020,
        };
        Assert.True(config.SearchFilter(item, "Lossy"));
    }

    // -- Audiobooks view --

    private static MediaItem Audiobook(string id, string? source = null) => new()
    {
        Id = id,
        Kind = MediaKind.Audiobook,
        Title = "The Fall of Hyperion",
        Artist = "Dan Simmons",
        Album = "Hyperion Cantos",
        Composer = "Victor Bevine",
        FileName = "hyperion.m4b",
        Source = source,
    };

    [Fact]
    public void AudiobooksConfig_is_registered()
    {
        Assert.NotNull(ListViewConfigs.Get("Audiobooks"));
    }

    [Fact]
    public void AudiobooksConfig_BaseFilter_accepts_local_audiobooks_only()
    {
        var cfg = ListViewConfigs.Get("Audiobooks")!;

        Assert.True(cfg.BaseFilter(Audiobook("b1")));
        Assert.False(cfg.BaseFilter(Music("m1")));                            // music stays in Music
        Assert.False(cfg.BaseFilter(Audiobook("b2", source: @"device:E:\"))); // an iPod's audiobooks belong to its device node
        Assert.False(cfg.BaseFilter(Audiobook("b3", source: "cdda")));
    }

    [Fact]
    public void AudiobooksConfig_SearchFilter_matches_title_author_book_narrator_filename()
    {
        var cfg = ListViewConfigs.Get("Audiobooks")!;
        var book = Audiobook("b1");

        Assert.True(cfg.SearchFilter(book, "Fall of"));
        Assert.True(cfg.SearchFilter(book, "simmons"));    // author, case-insensitive
        Assert.True(cfg.SearchFilter(book, "Cantos"));     // book/series
        Assert.True(cfg.SearchFilter(book, "Bevine"));     // narrator
        Assert.True(cfg.SearchFilter(book, "hyperion.m4b"));
        Assert.False(cfg.SearchFilter(book, "Rothfuss"));
    }

    [Fact]
    public void AudiobooksConfig_columns_speak_audiobook_and_duration_carries_hours()
    {
        var cfg = ListViewConfigs.Get("Audiobooks")!;
        var headers = cfg.Columns.Select(c => c.Header).ToList();

        // Audiobook vocabulary over the same tag fields (Artist=Author, Album=Book, Composer=Narrator)
        Assert.Contains("Author", headers);
        Assert.Contains("Book", headers);
        Assert.Contains("Narrator", headers);
        Assert.DoesNotContain("Artist", headers);
        Assert.DoesNotContain("Album", headers);

        // Books run hours - the Music view's m:ss format would drop the hours place.
        var duration = cfg.Columns.Single(c => c.Header == "Duration");
        Assert.Equal("h\\:mm\\:ss", duration.StringFormat);
    }

    [Fact]
    public void AudiobooksConfig_context_menu_has_no_cd_burn()
    {
        var cfg = ListViewConfigs.Get("Audiobooks")!;
        var headers = cfg.ContextMenuItems.Select(m => m.Header).ToList();

        Assert.Contains("Play", headers);
        Assert.Contains("Remove from Library", headers);
        Assert.DoesNotContain(headers, h => h?.Contains("Burn") == true);   // no audio-CD story for a 10-hour book
    }
}
