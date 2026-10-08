// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Reflection;

namespace OrgZ.Tests;

/// <summary>
/// Every sortable column sorts by a real property. Template columns had no sort property at all, so header
/// clicks on Title, Duration, Year, Plays, Track #, Bit Rate, Codec, Country and Rating did nothing; and a
/// column showing text built from a number has to sort by the number.
/// </summary>
public class GridSortColumnTests
{
    public static TheoryData<string> Views() => new() { "Music", "Radio", "Audiobooks", "Podcasts", "BadFormat", "CdAudio", "Favorites" };

    private static readonly Type ItemType = typeof(MediaItem);

    [Theory]
    [MemberData(nameof(Views))]
    public void Every_sortable_column_sorts_by_a_property_that_exists(string viewKey)
    {
        var config = ListViewConfigs.Get(viewKey);
        Assert.NotNull(config);

        foreach (var column in config!.Columns.Where(c => c.CanUserSort))
        {
            var path = column.SortPath ?? column.BindingPath;
            var property = ItemType.GetProperty(path, BindingFlags.Public | BindingFlags.Instance);
            Assert.True(property is not null, $"{viewKey}: column \"{column.Header}\" sorts by \"{path}\", which MediaItem doesn't have");
        }
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void No_column_sorts_numbers_as_text(string viewKey)
    {
        // Text made from a number: sorted as text, "10 of 12" comes before "3 of 12" and "96 kbps" after "320 kbps".
        string[] numbersAsText = [nameof(MediaItem.TrackDisplay), nameof(MediaItem.BitrateLabel), "RatingDisplay"];

        foreach (var column in ListViewConfigs.Get(viewKey)!.Columns.Where(c => c.CanUserSort))
        {
            Assert.DoesNotContain(column.SortPath ?? column.BindingPath, numbersAsText);
        }
    }

    [Fact]
    public void Rating_is_sortable()
    {
        var rating = ListViewConfigs.Get("Music")!.Columns.Single(c => c.Header == "Rating");

        Assert.True(rating.CanUserSort);
        Assert.Equal(nameof(MediaItem.Rating), rating.SortPath);
    }

    [Fact]
    public void Track_number_sorts_by_disc_then_track()
    {
        MediaItem T(uint? disc, uint? track) => new() { Id = $"{disc}-{track}", Kind = MediaKind.Music, Disc = disc, Track = track };
        var shuffled = new[] { T(2, 1), T(1, 10), T(1, 3), T(null, 2), T(1, 1), T(2, 12) };

        var sorted = shuffled.OrderBy(t => t.TrackSortKey).Select(t => t.Id);

        Assert.Equal(["-2", "1-1", "1-3", "1-10", "2-1", "2-12"], sorted);
    }
}
