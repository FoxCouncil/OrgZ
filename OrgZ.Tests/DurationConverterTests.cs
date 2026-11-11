// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Globalization;
using OrgZ.Converters;

namespace OrgZ.Tests;

/// <summary>
/// How a list writes a track's length. The old fixed format stopped its minutes at 59, so a
/// 65-minute track read as 5:00.
/// </summary>
public class DurationConverterTests
{
    [Theory]
    [InlineData(0, 0, 0, "0:00")]
    [InlineData(0, 0, 7, "0:07")]
    [InlineData(0, 3, 41, "3:41")]
    [InlineData(0, 59, 59, "59:59")]
    [InlineData(1, 0, 0, "1:00:00")]
    [InlineData(1, 5, 0, "1:05:00")]
    [InlineData(2, 3, 4, "2:03:04")]
    [InlineData(12, 34, 56, "12:34:56")]
    [InlineData(27, 0, 9, "27:00:09")]
    public void A_length_is_written_with_hours_only_when_it_has_them(int hours, int minutes, int seconds, string expected)
    {
        Assert.Equal(expected, DurationConverter.Format(new TimeSpan(hours, minutes, seconds)));
    }

    [Fact]
    public void Sixty_five_minutes_is_not_five_minutes()
    {
        Assert.Equal("1:05:00", DurationConverter.Format(TimeSpan.FromMinutes(65)));
    }

    [Fact]
    public void No_length_is_written_as_nothing()
    {
        Assert.Equal(string.Empty, DurationConverter.Format(null));
        Assert.Equal(string.Empty, DurationConverter.Instance.Convert(null, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal(string.Empty, DurationConverter.Instance.Convert("not a length", typeof(string), null, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Parts_of_a_second_are_dropped_not_rounded_up()
    {
        Assert.Equal("3:41", DurationConverter.Format(new TimeSpan(0, 0, 3, 41, 900)));
    }

    [Fact]
    public void The_text_is_the_same_in_every_language_setting()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            Assert.Equal("1:05:00", DurationConverter.Instance.Convert(TimeSpan.FromMinutes(65), typeof(string), null, CultureInfo.CurrentCulture));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void No_view_has_a_duration_column_that_drops_the_hours()
    {
        // Every list's Duration column either keeps the hours place always, or uses the
        // length-of-time form. A bare minutes-and-seconds format is the defect.
        var configs = new List<ListViewConfig>();
        foreach (var key in new[] { "Music", "Radio", "Favorites", "BadFormat", "CdAudio", "Podcasts", "Audiobooks" })
        {
            configs.Add(ListViewConfigs.Get(key)!);
        }

        configs.Add(ListViewConfigs.BuildDeviceConfig(NativePath.Of(@"E:\")));
        configs.Add(ListViewConfigs.BuildShareConfig("share-key"));
        configs.Add(ListViewConfigs.BuildDevicePlaylistConfig("dev-pl", ["a", "b"]));
        configs.Add(ListViewConfigs.BuildPlaylistConfig(1, ["a", "b"]));
        foreach (var kind in new[] { MediaKind.Music, MediaKind.Podcast, MediaKind.Audiobook })
        {
            configs.Add(ListViewConfigs.BuildDeviceKindConfig(NativePath.Of(@"E:\"), kind));
        }

        var durations = configs.SelectMany(c => c.Columns).Where(c => c.BindingPath == "Duration").ToList();

        Assert.NotEmpty(durations);
        Assert.All(durations, column => Assert.True(
            column.StringFormat == ColumnDef.DurationFormat || (column.StringFormat?.StartsWith('h') ?? false),
            $"{column.Header}: {column.StringFormat ?? "(no format)"}"));
    }
}
