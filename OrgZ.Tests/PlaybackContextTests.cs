// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using static OrgZ.Tests.TestHelpers;

namespace OrgZ.Tests;

public class PlaybackContextTests
{
    // -- Construction --

    [Fact]
    public void Constructor_StartItemInList_SetsCurrentToThatItem()
    {
        var list = MakeList(5);
        var ctx = new PlaybackContext(list, list[2]);

        Assert.Equal(list[2], ctx.CurrentItem);
        Assert.Equal(2, ctx.CurrentIndex);
        Assert.True(ctx.CurrentItem.IsPlaying);
    }

    [Fact]
    public void Constructor_StartItemNotInList_PrependsAndPlaysIt()
    {
        var list = MakeList(3);
        var orphan = Music("orphan");

        var ctx = new PlaybackContext(list, orphan);

        Assert.Equal(orphan, ctx.CurrentItem);
        Assert.Equal(0, ctx.CurrentIndex);
        Assert.Equal(4, ctx.Playlist.Count);
        Assert.True(orphan.IsPlaying);
    }

    [Fact]
    public void Constructor_OnlyCurrentItemIsPlaying()
    {
        var list = MakeList(5);
        var ctx = new PlaybackContext(list, list[0]);

        Assert.True(list[0].IsPlaying);
        for (int i = 1; i < list.Count; i++)
        {
            Assert.False(list[i].IsPlaying);
        }
    }

    // -- MoveNext / MovePrevious --

    [Fact]
    public void MoveNext_AdvancesAndUpdatesIsPlaying()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[0]);

        var next = ctx.MoveNext();

        Assert.Equal(list[1], next);
        Assert.True(list[1].IsPlaying);
        Assert.False(list[0].IsPlaying);
    }

    [Fact]
    public void MoveNext_AtEndWithRepeatOff_ReturnsNull()
    {
        var list = MakeList(2);
        var ctx = new PlaybackContext(list, list[1]);

        Assert.Null(ctx.MoveNext());
    }

    [Fact]
    public void MoveNext_AtEndWithRepeatAll_WrapsToFirst()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[2]) { RepeatMode = RepeatMode.All };

        var next = ctx.MoveNext();

        Assert.Equal(list[0], next);
        Assert.Equal(0, ctx.CurrentIndex);
    }

    [Theory]
    [InlineData(RepeatMode.Off)]
    [InlineData(RepeatMode.All)]
    [InlineData(RepeatMode.One)]
    public void PeekNext_says_where_MoveNext_goes_and_changes_nothing(RepeatMode repeat)
    {
        var items = MakeList(6);
        items[2].IsChecked = false;
        items[3].IsChecked = false;
        items[5].IsChecked = false;
        var ctx = new PlaybackContext(items, items[0]) { RepeatMode = repeat };

        for (var step = 0; step < 8; step++)
        {
            var (index, upcoming, playing) = (ctx.CurrentIndex, ctx.UpcomingItems.ToList(), items.Where(i => i.IsPlaying).ToList());

            var peeked = ctx.PeekNext();

            Assert.Equal(index, ctx.CurrentIndex);
            Assert.Equal(upcoming, ctx.UpcomingItems);
            Assert.Equal(playing, items.Where(i => i.IsPlaying).ToList());
            Assert.Same(peeked, ctx.MoveNext());
        }
    }

    [Fact]
    public void MoveNext_with_only_unticked_tracks_left_returns_null_and_stays()
    {
        var items = MakeList(3);
        items[1].IsChecked = false;
        items[2].IsChecked = false;
        var ctx = new PlaybackContext(items, items[0]);

        Assert.Null(ctx.PeekNext());
        Assert.Null(ctx.MoveNext());

        Assert.Equal(0, ctx.CurrentIndex);
        Assert.True(items[0].IsPlaying);
        Assert.False(items[2].IsPlaying);
    }

    [Fact]
    public void MoveNext_WithRepeatOne_ReturnsSameItem()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[1]) { RepeatMode = RepeatMode.One };

        var next = ctx.MoveNext();

        Assert.Equal(list[1], next);
        Assert.Equal(1, ctx.CurrentIndex);
    }

    [Fact]
    public void MovePrevious_AtStartWithRepeatOff_ReturnsNull()
    {
        var list = MakeList(2);
        var ctx = new PlaybackContext(list, list[0]);

        Assert.Null(ctx.MovePrevious());
    }

    [Fact]
    public void MovePrevious_AtStartWithRepeatAll_WrapsToLast()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[0]) { RepeatMode = RepeatMode.All };

        var prev = ctx.MovePrevious();

        Assert.Equal(list[2], prev);
        Assert.Equal(2, ctx.CurrentIndex);
    }

    [Fact]
    public void MovePrevious_NormalCase_GoesBack()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[2]);

        var prev = ctx.MovePrevious();

        Assert.Equal(list[1], prev);
        Assert.True(list[1].IsPlaying);
        Assert.False(list[2].IsPlaying);
    }

    // -- HasNext / HasPrevious --

    [Theory]
    [InlineData(RepeatMode.Off, 0, 3, true)]
    [InlineData(RepeatMode.Off, 2, 3, false)]
    [InlineData(RepeatMode.All, 2, 3, true)]
    [InlineData(RepeatMode.One, 2, 3, true)]
    public void HasNext_ReflectsRepeatMode(RepeatMode mode, int startIdx, int listSize, bool expected)
    {
        var list = MakeList(listSize);
        var ctx = new PlaybackContext(list, list[startIdx]) { RepeatMode = mode };
        Assert.Equal(expected, ctx.HasNext);
    }

    [Theory]
    [InlineData(RepeatMode.Off, 0, 3, false)]
    [InlineData(RepeatMode.Off, 1, 3, true)]
    [InlineData(RepeatMode.All, 0, 3, true)]
    public void HasPrevious_ReflectsRepeatMode(RepeatMode mode, int startIdx, int listSize, bool expected)
    {
        var list = MakeList(listSize);
        var ctx = new PlaybackContext(list, list[startIdx]) { RepeatMode = mode };
        Assert.Equal(expected, ctx.HasPrevious);
    }

    // -- Contains / JumpTo --

    [Fact]
    public void Contains_ReturnsTrueForListItem()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[0]);

        Assert.True(ctx.Contains(list[2]));
        Assert.False(ctx.Contains(Music("not-in-list")));
    }

    [Fact]
    public void JumpTo_ItemInList_MovesAndUpdatesIsPlaying()
    {
        var list = MakeList(5);
        var ctx = new PlaybackContext(list, list[0]);

        var ok = ctx.JumpTo(list[3]);

        Assert.True(ok);
        Assert.Equal(list[3], ctx.CurrentItem);
        Assert.True(list[3].IsPlaying);
        Assert.False(list[0].IsPlaying);
    }

    [Fact]
    public void JumpTo_ItemNotInList_ReturnsFalse()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[0]);

        var ok = ctx.JumpTo(Music("not-here"));

        Assert.False(ok);
        Assert.Equal(list[0], ctx.CurrentItem);
    }

    // -- InsertNext / Append / Queue ops --

    [Fact]
    public void InsertNext_PlacesItemImmediatelyAfterCurrent()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[0]);
        var newItem = Music("inserted");

        ctx.InsertNext(newItem);

        Assert.Equal(newItem, ctx.Playlist[1]);
        Assert.Equal(newItem, ctx.UpcomingItems[0]);
    }

    [Fact]
    public void InsertNext_ThenMoveNext_PlaysInserted()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[0]);
        var newItem = Music("inserted");

        ctx.InsertNext(newItem);
        var next = ctx.MoveNext();

        Assert.Equal(newItem, next);
    }

    [Fact]
    public void Append_AddsToEnd()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[0]);
        var added = Music("appended");

        ctx.Append(added);

        Assert.Equal(added, ctx.Playlist[^1]);
        Assert.Equal(added, ctx.UpcomingItems[^1]);
    }

    [Fact]
    public void RemoveFromUpcoming_RemovesItemAndShrinksPlaylist()
    {
        var list = MakeList(5);
        var ctx = new PlaybackContext(list, list[0]);
        var originalCount = ctx.Playlist.Count;
        var doomedItem = ctx.UpcomingItems[1]; // playlist[2]

        ctx.RemoveFromUpcoming(1);

        Assert.Equal(originalCount - 1, ctx.Playlist.Count);
        Assert.DoesNotContain(doomedItem, ctx.Playlist);
        Assert.DoesNotContain(doomedItem, ctx.UpcomingItems);
    }

    [Fact]
    public void RemoveFromUpcoming_OutOfRange_NoOp()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[0]);
        var originalCount = ctx.Playlist.Count;

        ctx.RemoveFromUpcoming(99);
        ctx.RemoveFromUpcoming(-1);

        Assert.Equal(originalCount, ctx.Playlist.Count);
    }

    [Fact]
    public void MoveInUpcoming_ReordersItem()
    {
        var list = MakeList(5);
        var ctx = new PlaybackContext(list, list[0]);
        // Upcoming = [list[1], list[2], list[3], list[4]]
        var first = ctx.UpcomingItems[0];

        ctx.MoveInUpcoming(0, 2);

        // first should now be at index 2 of upcoming
        Assert.Equal(first, ctx.UpcomingItems[2]);
    }

    [Fact]
    public void ClearUpcoming_LeavesOnlyCurrentBehind()
    {
        var list = MakeList(5);
        var ctx = new PlaybackContext(list, list[0]);

        ctx.ClearUpcoming();

        Assert.Single(ctx.Playlist);
        Assert.Empty(ctx.UpcomingItems);
        Assert.Equal(list[0], ctx.CurrentItem);
    }

    [Fact]
    public void ClearUpcoming_WhenAlreadyAtEnd_NoOp()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[2]);

        ctx.ClearUpcoming();

        Assert.Equal(3, ctx.Playlist.Count);
        Assert.Empty(ctx.UpcomingItems);
    }

    // -- Shuffle --

    [Fact]
    public void Constructor_WithShuffle_PinsCurrentToIndexZero()
    {
        var list = MakeList(20);
        var pickedItem = list[7];

        var ctx = new PlaybackContext(list, pickedItem, shuffle: true);

        Assert.True(ctx.IsShuffled);
        Assert.Equal(0, ctx.CurrentIndex);
        Assert.Equal(pickedItem, ctx.CurrentItem);
        Assert.Equal(20, ctx.Playlist.Count);
    }

    [Fact]
    public void SetShuffle_OnAfterOff_RebuildsAndPinsCurrent()
    {
        var list = MakeList(15);
        var ctx = new PlaybackContext(list, list[5]);

        ctx.SetShuffle(true);

        Assert.True(ctx.IsShuffled);
        Assert.Equal(list[5], ctx.CurrentItem);
        Assert.Equal(0, ctx.CurrentIndex);
        Assert.Equal(15, ctx.Playlist.Count);
    }

    [Fact]
    public void SetShuffle_OffAfterOn_RestoresOriginalOrder()
    {
        var list = MakeList(10);
        var ctx = new PlaybackContext(list, list[3], shuffle: true);

        ctx.SetShuffle(false);

        Assert.False(ctx.IsShuffled);
        // Original list order restored
        for (int i = 0; i < list.Count; i++)
        {
            Assert.Equal(list[i], ctx.Playlist[i]);
        }
        Assert.Equal(list[3], ctx.CurrentItem);
        Assert.Equal(3, ctx.CurrentIndex);
    }

    [Fact]
    public void SetShuffle_NoOpWhenAlreadyMatching()
    {
        var list = MakeList(5);
        var ctx = new PlaybackContext(list, list[2]);

        ctx.SetShuffle(false); // already off
        Assert.False(ctx.IsShuffled);

        ctx.SetShuffle(true);
        ctx.SetShuffle(true); // calling on twice should be idempotent
        Assert.True(ctx.IsShuffled);
        Assert.Equal(list[2], ctx.CurrentItem);
    }

    // -- Album shuffle --

    /// <summary>3 albums x 3 tracks, in-order, plus one untagged single at the end.</summary>
    private static List<MediaItem> MakeAlbumList()
    {
        var list = new List<MediaItem>();
        foreach (var album in new[] { "Alpha", "Beta", "Gamma" })
        {
            for (int i = 0; i < 3; i++)
            {
                list.Add(Music($"{album}-{i}", title: $"{album} {i}", album: album));
            }
        }

        list.Add(Music("single", title: "Single"));
        return list;
    }

    [Fact]
    public void AlbumShuffle_KeepsAlbumsContiguousAndInTrackOrder()
    {
        var list = MakeAlbumList();
        var ctx = new PlaybackContext(list, list[0], shuffle: true, shuffleBy: ShuffleBy.Album);

        Assert.True(ctx.IsShuffled);
        Assert.Equal(ShuffleBy.Album, ctx.ShuffleBy);
        Assert.Equal(list.Count, ctx.Playlist.Count);

        // Every album's tracks appear as one contiguous run, in 0,1,2 order.
        foreach (var album in new[] { "Alpha", "Beta", "Gamma" })
        {
            var positions = ctx.Playlist
                .Select((item, index) => (item, index))
                .Where(x => x.item.Album == album)
                .Select(x => x.index)
                .ToList();

            Assert.Equal(3, positions.Count);
            Assert.Equal(positions[0] + 1, positions[1]);
            Assert.Equal(positions[1] + 1, positions[2]);
            Assert.Equal($"{album}-0", ctx.Playlist[positions[0]].Id);
            Assert.Equal($"{album}-1", ctx.Playlist[positions[1]].Id);
            Assert.Equal($"{album}-2", ctx.Playlist[positions[2]].Id);
        }
    }

    [Fact]
    public void AlbumShuffle_CurrentTracksAlbumLeadsAndPreviousWalksBack()
    {
        var list = MakeAlbumList();
        var beta1 = list.First(i => i.Id == "Beta-1");
        var ctx = new PlaybackContext(list, beta1, shuffle: true, shuffleBy: ShuffleBy.Album);

        // Beta leads: current is its middle track, so index 1, with Beta-0 behind it.
        Assert.Equal(beta1, ctx.CurrentItem);
        Assert.Equal(1, ctx.CurrentIndex);
        Assert.Equal("Beta-0", ctx.Playlist[0].Id);
        Assert.Equal("Beta-2", ctx.Playlist[2].Id);

        Assert.Equal("Beta-0", ctx.MovePrevious()!.Id);
    }

    [Fact]
    public void SetShuffle_SwitchingShuffleByReordersLiveQueue()
    {
        var list = MakeAlbumList();
        var ctx = new PlaybackContext(list, list[0], shuffle: true, shuffleBy: ShuffleBy.Song);
        Assert.Equal(ShuffleBy.Song, ctx.ShuffleBy);

        ctx.SetShuffle(true, ShuffleBy.Album);

        Assert.Equal(ShuffleBy.Album, ctx.ShuffleBy);
        Assert.True(ctx.IsShuffled);
        Assert.Equal(list[0], ctx.CurrentItem);
        Assert.Equal(list.Count, ctx.Playlist.Count);

        // Current track's album must lead after the reorder too.
        Assert.Equal("Alpha", ctx.Playlist[ctx.CurrentIndex].Album);
    }

    [Fact]
    public void AlbumShuffle_UntaggedTrackSurvivesAsSingleton()
    {
        var list = MakeAlbumList();
        var ctx = new PlaybackContext(list, list[0], shuffle: true, shuffleBy: ShuffleBy.Album);

        Assert.Single(ctx.Playlist, i => i.Id == "single");
    }

    [Fact]
    public void AlbumShuffle_ThenOff_RestoresOriginalOrder()
    {
        var list = MakeAlbumList();
        var ctx = new PlaybackContext(list, list[4], shuffle: true, shuffleBy: ShuffleBy.Album);

        ctx.SetShuffle(false);

        Assert.False(ctx.IsShuffled);
        for (int i = 0; i < list.Count; i++)
        {
            Assert.Equal(list[i], ctx.Playlist[i]);
        }
        Assert.Equal(4, ctx.CurrentIndex);
    }

    // -- Release --

    [Fact]
    public void Release_ClearsCurrentIsPlaying()
    {
        var list = MakeList(3);
        var ctx = new PlaybackContext(list, list[1]);
        Assert.True(list[1].IsPlaying);

        ctx.Release();

        Assert.False(list[1].IsPlaying);
    }

    // -- IsPlaying ownership invariant --

    [Fact]
    public void OnlyOneItemIsPlayingAtAnyTime()
    {
        var list = MakeList(5);
        var ctx = new PlaybackContext(list, list[0]);

        AssertExactlyOnePlaying(list);
        ctx.MoveNext();
        AssertExactlyOnePlaying(list);
        ctx.MoveNext();
        AssertExactlyOnePlaying(list);
        ctx.MovePrevious();
        AssertExactlyOnePlaying(list);
        ctx.JumpTo(list[4]);
        AssertExactlyOnePlaying(list);
    }

    private static void AssertExactlyOnePlaying(List<MediaItem> items)
    {
        var playing = items.Count(i => i.IsPlaying);
        Assert.Equal(1, playing);
    }

    // -- Shuffle mid-playback --

    [Fact]
    public void SetShuffle_OnMidPlayback_PinsCurrentAndPreservesAllTracks()
    {
        var list = MakeList(10);
        var ctx = new PlaybackContext(list, list[0]);
        ctx.MoveNext(); // now at index 1
        ctx.MoveNext(); // now at index 2

        var currentBefore = ctx.CurrentItem;

        ctx.SetShuffle(true);

        Assert.Equal(currentBefore, ctx.CurrentItem);
        Assert.Equal(0, ctx.CurrentIndex);
        Assert.Equal(10, ctx.Playlist.Count);
        Assert.True(ctx.IsShuffled);
    }

    [Fact]
    public void SetShuffle_OffMidPlayback_RestoresOriginalOrderAndFindsCurrentPosition()
    {
        var list = MakeList(10);
        var ctx = new PlaybackContext(list, list[3], shuffle: true);

        // Advance a few in shuffled order
        ctx.MoveNext();
        ctx.MoveNext();
        var currentItem = ctx.CurrentItem;

        ctx.SetShuffle(false);

        // Current item should still be the same track
        Assert.Equal(currentItem, ctx.CurrentItem);
        Assert.False(ctx.IsShuffled);
        // Original order restored
        for (int i = 0; i < list.Count; i++)
        {
            Assert.Equal(list[i], ctx.Playlist[i]);
        }
        // CurrentIndex should point to the right position in the original order
        Assert.Equal(list.IndexOf(currentItem), ctx.CurrentIndex);
    }

    [Fact]
    public void SetShuffle_OnThenOff_FullCycle_NoTracksLost()
    {
        var list = MakeList(20);
        var ctx = new PlaybackContext(list, list[5]);

        ctx.SetShuffle(true);
        ctx.MoveNext();
        ctx.MoveNext();
        ctx.MoveNext();

        ctx.SetShuffle(false);

        // Every original track must still be present
        foreach (var item in list)
        {
            Assert.Contains(item, ctx.Playlist);
        }
        Assert.Equal(20, ctx.Playlist.Count);
    }

    // -- Upcoming list maintenance --

    [Fact]
    public void UpcomingItems_RebuildsOnIndexChange()
    {
        var list = MakeList(5);
        var ctx = new PlaybackContext(list, list[0]);

        Assert.Equal(4, ctx.UpcomingItems.Count);

        ctx.MoveNext();
        Assert.Equal(3, ctx.UpcomingItems.Count);
        Assert.Equal(list[2], ctx.UpcomingItems[0]);

        ctx.JumpTo(list[4]);
        Assert.Empty(ctx.UpcomingItems);
    }
}
