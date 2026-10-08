// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using OrgZ.ViewModels;

namespace OrgZ.Tests;

/// <summary>
/// The track list keeps its rows and changes them in place instead of being handed a new list. A new list
/// redraws every row - 31,000 on a full iPod - which is the blank blink; a sync used to cause one after every
/// playlist even when nothing on screen changed.
/// </summary>
public class GridInPlaceUpdateTests
{
    private static List<MediaItem> Tracks(int count)
        => Enumerable.Range(0, count).Select(i => new MediaItem { Id = $"t{i}", Kind = MediaKind.Music, Title = $"Track {i}" }).ToList();

    private static (ObservableCollection<MediaItem> Shown, List<NotifyCollectionChangedEventArgs> Changes) Showing(IEnumerable<MediaItem> rows)
    {
        var shown = new ObservableCollection<MediaItem>(rows);
        var changes = new List<NotifyCollectionChangedEventArgs>();
        shown.CollectionChanged += (_, e) => changes.Add(e);
        return (shown, changes);
    }

    [Fact]
    public void The_same_rows_change_nothing_at_all()
    {
        var tracks = Tracks(5);
        var (shown, changes) = Showing(tracks);

        Assert.True(MainWindowViewModel.UpdateInPlace(shown, [.. tracks]));

        Assert.Empty(changes);
    }

    [Fact]
    public void A_track_added_at_the_end_is_one_insert()
    {
        var tracks = Tracks(6);
        var (shown, changes) = Showing(tracks.Take(5));

        Assert.True(MainWindowViewModel.UpdateInPlace(shown, tracks));

        Assert.Equal(tracks, shown);
        var change = Assert.Single(changes);
        Assert.Equal(NotifyCollectionChangedAction.Add, change.Action);
    }

    [Fact]
    public void Rows_added_and_removed_in_the_middle_land_in_order()
    {
        var tracks = Tracks(8);
        var (shown, changes) = Showing([tracks[0], tracks[1], tracks[2], tracks[5], tracks[7]]);
        List<MediaItem> wanted = [tracks[0], tracks[2], tracks[3], tracks[4], tracks[5], tracks[6], tracks[7]];

        Assert.True(MainWindowViewModel.UpdateInPlace(shown, wanted));

        Assert.Equal(wanted, shown);
        Assert.DoesNotContain(changes, c => c.Action == NotifyCollectionChangedAction.Reset);
        Assert.Equal(4, changes.Count);   // one removal, three inserts
    }

    [Fact]
    public void Everything_removed_empties_the_list_in_place()
    {
        var (shown, _) = Showing(Tracks(3));

        Assert.True(MainWindowViewModel.UpdateInPlace(shown, []));

        Assert.Empty(shown);
    }

    [Fact]
    public void A_reordered_list_is_left_for_a_rebuild()
    {
        var tracks = Tracks(4);
        var (shown, changes) = Showing(tracks);

        Assert.False(MainWindowViewModel.UpdateInPlace(shown, [tracks[1], tracks[0], tracks[2], tracks[3]]));

        Assert.Empty(changes);
        Assert.Equal(tracks, shown);
    }

    [Fact]
    public void Too_many_changes_are_left_for_a_rebuild()
    {
        var tracks = Tracks(MainWindowViewModel.MaxInPlaceChanges + 10);
        var (shown, changes) = Showing(tracks.Take(5));

        Assert.False(MainWindowViewModel.UpdateInPlace(shown, tracks));

        Assert.Empty(changes);
    }

    [Fact]
    public void Rows_are_compared_as_the_same_objects_not_as_equal_looking_ones()
    {
        var original = Tracks(2);
        var lookalike = new MediaItem { Id = original[1].Id, Kind = MediaKind.Music, Title = original[1].Title };
        var (shown, _) = Showing(original);

        Assert.True(MainWindowViewModel.UpdateInPlace(shown, [original[0], lookalike]));

        Assert.Same(lookalike, shown[1]);
    }
}
