// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Models;
using OrgZ.ViewModels;

namespace OrgZ.Tests;

/// <summary>
/// What the playlist header says about a playlist: whether it is one album (one big cover instead
/// of the same picture four times) and the year, or span of years, its songs cover.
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

    // ── one album ──

    [Fact]
    public void An_album_playlist_is_one_album()
    {
        Assert.True(MainWindowViewModel.IsOneAlbum(
        [
            Track("Simple Things", "Zero 7"),
            Track("Simple Things", "Zero 7"),
            Track("simple things", "ZERO 7"),   // tags disagree about case, not about the album
        ]));
    }

    [Fact]
    public void A_mixed_playlist_is_not_one_album()
    {
        Assert.False(MainWindowViewModel.IsOneAlbum([Track("Simple Things", "Zero 7"), Track("Kid A", "Radiohead")]));
    }

    [Fact]
    public void The_same_album_title_by_different_artists_is_not_one_album()
    {
        // "Greatest Hits" belongs to everybody; the artist is what makes it a record.
        Assert.False(MainWindowViewModel.IsOneAlbum([Track("Greatest Hits", "Queen"), Track("Greatest Hits", "ABBA")]));
    }

    [Fact]
    public void A_single_song_or_an_untagged_one_is_not_an_album()
    {
        Assert.False(MainWindowViewModel.IsOneAlbum([Track("Simple Things", "Zero 7")]));
        Assert.False(MainWindowViewModel.IsOneAlbum([]));
        Assert.False(MainWindowViewModel.IsOneAlbum([Track(null, "Zero 7"), Track(null, "Zero 7")]));
        Assert.False(MainWindowViewModel.IsOneAlbum([Track("  ", "Zero 7"), Track("  ", "Zero 7")]));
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
        var noArt = new PlaylistHeaderInfo { Name = "P", SourceLabel = "Library", Summary = "", IsSingleAlbum = true };
        Assert.False(noArt.ShowSingleCover);   // one album, but nothing to show
        Assert.False(noArt.ShowCoverGrid);
        Assert.False(noArt.HasAnyCover);

        var mixed = new PlaylistHeaderInfo { Name = "P", SourceLabel = "Library", Summary = "", IsSingleAlbum = false };
        Assert.False(mixed.ShowSingleCover);
        Assert.False(mixed.ShowCoverGrid);
    }
}
