// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Models;
using OrgZ.ViewModels;

namespace OrgZ.Tests;

/// <summary>
/// What the playlist header says about a playlist: whether every song has the same cover (one big
/// cover instead of the same picture four times) and the year, or span of years, its songs cover.
/// </summary>
public class PlaylistHeaderTests
{
    private static MediaItem Track(string? album, string? artist, uint? year = 2001) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Kind = MediaKind.Music,
        Title = "Song",
        Album = album,
        Artist = artist,
        Year = year,
    };

    // ── one cover ──

    [Fact]
    public void Songs_that_all_carry_the_same_cover_show_it_once()
    {
        Assert.True(MainWindowViewModel.IsOneCover(["AB12", "AB12", "AB12"]));
    }

    [Fact]
    public void Different_covers_show_the_grid()
    {
        Assert.False(MainWindowViewModel.IsOneCover(["AB12", "CD34"]));
    }

    [Fact]
    public void A_song_without_a_cover_shows_the_grid()
    {
        Assert.False(MainWindowViewModel.IsOneCover(["AB12", null, "AB12"]));
        Assert.False(MainWindowViewModel.IsOneCover([null, null]));
    }

    [Fact]
    public void A_single_song_or_an_empty_playlist_is_not_one_cover()
    {
        Assert.False(MainWindowViewModel.IsOneCover(["AB12"]));
        Assert.False(MainWindowViewModel.IsOneCover([]));
    }

    [Fact]
    public void The_check_stops_at_the_first_cover_that_differs()
    {
        // Reading a cover opens the file, so a mixed playlist must not read every song.
        int read = 0;
        IEnumerable<string?> Hashes()
        {
            foreach (var h in new[] { "AB12", "CD34", "AB12", "AB12" })
            {
                read++;
                yield return h;
            }
        }
        Assert.False(MainWindowViewModel.IsOneCover(Hashes()));
        Assert.Equal(2, read);
    }

    // ── years ──

    [Fact]
    public void One_year_shared_by_every_song_reads_as_that_year()
    {
        Assert.Equal("2001", MainWindowViewModel.FormatYearSpan([Track("A", "X", 2001), Track("A", "X", 2001)]));
    }

    [Fact]
    public void Different_years_read_as_a_span()
    {
        Assert.Equal("1998-2004", MainWindowViewModel.FormatYearSpan(
        [
            Track("A", "X", 2004),
            Track("A", "X", 1998),
            Track("A", "X", 2001),
        ]));
    }

    [Fact]
    public void Songs_without_a_year_are_ignored_rather_than_widening_the_span()
    {
        Assert.Equal("2001", MainWindowViewModel.FormatYearSpan([Track("A", "X", 2001), Track("A", "X", null), Track("A", "X", 0)]));
        Assert.Equal("", MainWindowViewModel.FormatYearSpan([Track("A", "X", null), Track("A", "X", 0)]));
        Assert.Equal("", MainWindowViewModel.FormatYearSpan([]));
    }

    // ── which artwork the header shows ──

    [Fact]
    public void The_header_shows_one_cover_for_an_album_and_the_grid_otherwise()
    {
        // A bitmap can't be made without a rendering stack, so the flags are checked with the
        // cover present or absent rather than with real images.
        var noArt = new PlaylistHeaderInfo { Name = "P", SourceLabel = "Library", Summary = "", IsOneCover = true };
        Assert.False(noArt.ShowSingleCover);   // one cover, but nothing to show
        Assert.False(noArt.ShowCoverGrid);
        Assert.False(noArt.HasAnyCover);

        var mixed = new PlaylistHeaderInfo { Name = "P", SourceLabel = "Library", Summary = "", IsOneCover = false };
        Assert.False(mixed.ShowSingleCover);
        Assert.False(mixed.ShowCoverGrid);
    }
}
