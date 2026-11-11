// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.Podcast;

namespace OrgZ.Tests;

/// <summary>
/// What the player is handed for a podcast episode. The audio address is written by the feed's
/// publisher, so it is streamed only when it is a web address; anything else would make this
/// computer open a file or sign in to a server the publisher chose.
/// </summary>
public class EpisodeSourceTests
{
    private static bool Present(string _) => true;

    private static bool Absent(string _) => false;

    [Fact]
    public void A_downloaded_episode_plays_from_its_file()
    {
        var choice = EpisodeSource.Choose("/podcasts/ep1.mp3", "https://cdn.example/ep1.mp3", Present);

        Assert.Equal(new EpisodeSource.Choice("/podcasts/ep1.mp3", IsLocal: true), choice);
    }

    [Fact]
    public void An_episode_that_is_not_downloaded_streams_from_its_web_address()
    {
        var choice = EpisodeSource.Choose(null, "  https://cdn.example/ep1.mp3?token=1  ", Absent);

        Assert.Equal(new EpisodeSource.Choice("https://cdn.example/ep1.mp3?token=1", IsLocal: false), choice);
    }

    [Fact]
    public void A_download_that_is_gone_is_not_played_as_if_it_were_an_address()
    {
        Assert.Null(EpisodeSource.Choose("/podcasts/gone.mp3", "https://cdn.example/ep1.mp3", Absent));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("file://attacker.example/share/ep1.mp3")]
    [InlineData("file:///C:/Users/someone/private.wav")]
    [InlineData("smb://attacker.example/share/ep1.mp3")]
    [InlineData(@"\\attacker.example\share\ep1.mp3")]
    [InlineData(@"C:\Users\someone\private.wav")]
    [InlineData("/etc/passwd")]
    [InlineData("ftp://cdn.example/ep1.mp3")]
    [InlineData("rtsp://cdn.example/ep1")]
    [InlineData("dvd://")]
    [InlineData("cdda://")]
    [InlineData("screen://")]
    [InlineData("cdn.example/ep1.mp3")]
    public void An_address_that_is_not_a_web_address_is_never_streamed(string? enclosureUrl)
    {
        Assert.Null(EpisodeSource.Choose(null, enclosureUrl, Present));
        Assert.False(EpisodeSource.IsStreamable(enclosureUrl));
    }

    [Theory]
    [InlineData("https://cdn.example/ep1.mp3")]
    [InlineData("http://cdn.example/ep1.mp3")]
    [InlineData("HTTPS://CDN.EXAMPLE/EP1.MP3")]
    public void A_web_address_can_be_streamed(string enclosureUrl)
    {
        Assert.True(EpisodeSource.IsStreamable(enclosureUrl));
    }
}
