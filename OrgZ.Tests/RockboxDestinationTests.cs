// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Helpers;
using OrgZ.Models;
using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// Where a file lands on a filesystem player (Rockbox, or any plain mass-storage player). The
/// folder and file names come from tags, feed titles and playlist names, which anyone can
/// write. A name of ".." means "the folder above", so two of them walked a track off the
/// device and onto the computer. These tests copy to a mount folder that sits inside two outer
/// folders, and then look in the outer folders.
/// </summary>
public class RockboxDestinationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("orgz-rbxdest-").FullName;
    private readonly string _mount;
    private readonly string _source;

    public RockboxDestinationTests()
    {
        _mount = Path.Combine(_root, "outer", "inner", "PLAYER");
        Directory.CreateDirectory(_mount);

        _source = Path.Combine(_root, "library", "song.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(_source)!);
        File.WriteAllBytes(_source, new byte[64]);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private IPodDevice Player() => IPodDevice.For(new ConnectedDevice { MountPath = _mount, DeviceType = DeviceType.RockboxOther, Name = "PLAYER" });

    /// <summary>Every file under the test root that is not on the device and is not the source.</summary>
    private List<string> FilesOffTheDevice()
        => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Where(f => !DevicePath.IsUnder(_mount, f) && !string.Equals(f, _source, StringComparison.OrdinalIgnoreCase))
            .ToList();

    private MediaItem Track(string? artist, string? album, string? fileName = "song.mp3")
        => new() { Id = "t1", Kind = MediaKind.Music, Title = "Song", Artist = artist, Album = album, FileName = fileName, FilePath = _source };

    // ── The names ─────────────────────────────────────────────

    [Theory]
    [InlineData(".", "_")]
    [InlineData("..", "__")]
    public void A_name_that_means_a_folder_is_not_kept_as_a_name(string name, string cleaned)
    {
        Assert.Equal(cleaned, SafeName.ReplaceOnly(name));
        Assert.Equal(cleaned, SafeName.For(name, SafeName.Style.Replace));
    }

    [Theory]
    [InlineData(SafeName.Style.ReplaceOnly)]
    [InlineData(SafeName.Style.Replace)]
    [InlineData(SafeName.Style.ReplaceTrimTrailing)]
    [InlineData(SafeName.Style.ReplaceOrUnknown)]
    [InlineData(SafeName.Style.Drop)]
    public void No_style_gives_back_a_name_that_means_a_folder(SafeName.Style style)
    {
        foreach (var name in new[] { ".", "..", " .. ", "../", "..\\", "/..", ". ", " ." })
        {
            var cleaned = SafeName.For(name, style);

            Assert.NotEqual(".", cleaned);
            Assert.NotEqual("..", cleaned);
        }
    }

    [Theory]
    [InlineData("...")]
    [InlineData(".hidden")]
    [InlineData("..And Justice for All")]
    [InlineData("Vol. 4")]
    [InlineData("R.E.M.")]
    [InlineData("a..b")]
    public void A_real_name_with_dots_in_it_is_not_changed(string name)
    {
        Assert.Equal(name, SafeName.ReplaceOnly(name));
    }

    // ── A track ───────────────────────────────────────────────

    [Fact]
    public async Task A_track_whose_artist_and_album_are_dot_dot_stays_on_the_device()
    {
        var added = await Player().AddTrackAsync(Track("..", ".."), ffmpegPath: "");

        Assert.True(DevicePath.IsUnder(_mount, added.FilePath), added.FilePath);
        Assert.True(File.Exists(added.FilePath));
        Assert.Equal(Path.Combine(_mount, "Music", "__", "__", "song.mp3"), added.FilePath);
        Assert.Empty(FilesOffTheDevice());
    }

    [Fact]
    public async Task A_track_whose_file_name_is_dot_dot_stays_on_the_device()
    {
        var added = await Player().AddTrackAsync(Track("Artist", "Album", fileName: ".."), ffmpegPath: "");

        Assert.True(DevicePath.IsUnder(_mount, added.FilePath), added.FilePath);
        Assert.Empty(FilesOffTheDevice());
    }

    [Theory]
    [InlineData("../../..", "Album")]
    [InlineData("..\\..\\..", "Album")]
    [InlineData("Artist", "../../../outside")]
    [InlineData("/", "/")]
    [InlineData("C:", "Windows")]
    public async Task A_track_whose_tags_look_like_a_path_stays_on_the_device(string artist, string album)
    {
        var added = await Player().AddTrackAsync(Track(artist, album), ffmpegPath: "");

        Assert.True(DevicePath.IsUnder(Path.Combine(_mount, "Music"), added.FilePath), added.FilePath);
        Assert.Empty(FilesOffTheDevice());
    }

    [Fact]
    public async Task An_ordinary_track_lands_under_music_artist_album()
    {
        var added = await Player().AddTrackAsync(Track("Fox Council", "First Light"), ffmpegPath: "");

        Assert.Equal(Path.Combine(_mount, "Music", "Fox Council", "First Light", "song.mp3"), added.FilePath);
    }

    // ── A podcast episode ─────────────────────────────────────

    [Fact]
    public async Task An_episode_whose_show_is_dot_dot_stays_in_the_podcasts_folder()
    {
        var push = new PodcastPush(_source, Title: "..", Show: "..", Description: null, FeedUrl: null, PubDateUtc: DateTime.UtcNow, LengthMs: 1000);

        var added = await Player().AddPodcastsAsync([push], ffmpegPath: "");

        Assert.Equal(1, added);
        Assert.True(File.Exists(Path.Combine(_mount, "Podcasts", "__", "__.mp3")));
        Assert.Empty(FilesOffTheDevice());

        // The playlist entry names the same place the file went.
        Assert.Contains("/Podcasts/__/__.mp3", File.ReadAllLines(Path.Combine(_mount, "Podcasts", "Podcasts.m3u8")));
    }

    // ── A playlist ────────────────────────────────────────────

    [Fact]
    public async Task A_playlist_named_dot_dot_stays_in_the_playlists_folder()
    {
        await Player().CreatePlaylistAsync("..", []);

        Assert.True(File.Exists(Path.Combine(_mount, "Playlists", "__.m3u8")));
        Assert.Empty(FilesOffTheDevice());
    }
}
