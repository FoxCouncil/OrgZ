// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.ViewModels;

namespace OrgZ.Tests;

/// <summary>
/// The file names laid out on a data disc. A disc burned on macOS or Linux is read on Windows,
/// so the names are cleaned with one fixed character set and not with the set of the machine
/// that burns it.
/// </summary>
public class DataDiscFileListTests
{
    private static MediaItem Track(string file, string? artist, string? album) => new()
    {
        Id = file,
        Kind = MediaKind.Music,
        FilePath = Path.Combine(Path.GetTempPath(), file),
        Artist = artist,
        Album = album,
    };

    [Fact]
    public void Names_hold_no_character_that_windows_refuses_on_any_platform()
    {
        var files = MainWindowViewModel.BuildDataFileList([Track("a.mp3", "AC:DC?", "Who \"Me\" <1>|*")]);

        Assert.Equal("AC_DC_/Who _Me_ _1___/a.mp3", Assert.Single(files).DiscPath);
    }

    [Fact]
    public void A_slash_in_a_tag_does_not_make_a_folder()
    {
        var files = MainWindowViewModel.BuildDataFileList([Track("a.mp3", "AC/DC", @"Back\Black")]);

        Assert.Equal("AC_DC/Back_Black/a.mp3", Assert.Single(files).DiscPath);
    }

    [Fact]
    public void Missing_tags_get_the_placeholder_folders()
    {
        var files = MainWindowViewModel.BuildDataFileList([Track("a.mp3", null, "  ")]);

        Assert.Equal("Unknown Artist/Unknown Album/a.mp3", Assert.Single(files).DiscPath);
    }

    [Fact]
    public void Two_files_with_one_name_in_one_folder_both_get_a_place()
    {
        var one = Track("a.mp3", "A", "B");
        var two = Track("a.mp3", "A", "B");

        var files = MainWindowViewModel.BuildDataFileList([one, two]);

        Assert.Equal(["A/B/a.mp3", "A/B/a (2).mp3"], files.Select(f => f.DiscPath));
    }
}
