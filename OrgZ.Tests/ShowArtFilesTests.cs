// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// A podcast sync downloads each show's cover to a temp file, to draw it into the device's
/// artwork database. The tests download from a web server on this computer with the app's
/// own downloader and look at the real files.
/// </summary>
[Collection(RealSocketCollection.Name)]
public sealed class ShowArtFilesTests : IDisposable
{
    private readonly LoopbackHttpServer _server = new() { Body = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 0xFF, 0xD9] };

    public void Dispose() => _server.Dispose();

    [Fact]
    public void The_cover_files_are_there_during_the_sync_and_gone_after_it()
    {
        string first;
        string second;

        using (var covers = new ShowArtFiles())
        {
            first = covers.For(101, _server.Url("show-one/cover.jpg")) ?? throw new InvalidOperationException("The first cover did not download");
            second = covers.For(202, _server.Url("show-two/cover.jpg")) ?? throw new InvalidOperationException("The second cover did not download");

            Assert.NotEqual(first, second);
            Assert.Equal(_server.Body, File.ReadAllBytes(first));
            Assert.Equal(_server.Body, File.ReadAllBytes(second));
        }

        Assert.False(File.Exists(first), "The first cover file is still there after the sync");
        Assert.False(File.Exists(second), "The second cover file is still there after the sync");
    }

    [Fact]
    public void A_show_is_downloaded_once_for_all_its_episodes()
    {
        using var covers = new ShowArtFiles();
        var url = _server.Url("show/cover.jpg");

        var forFirstEpisode = covers.For(101, url);
        var forSecondEpisode = covers.For(101, url);

        Assert.NotNull(forFirstEpisode);
        Assert.Equal(forFirstEpisode, forSecondEpisode);
        Assert.Equal(1, _server.Requests);
    }

    [Fact]
    public void A_show_with_no_cover_has_no_file_and_does_not_stop_the_others()
    {
        using var covers = new ShowArtFiles();

        Assert.Null(covers.For(101, null));
        Assert.Null(covers.For(202, ""));

        // An address nothing answers on: the server's own port after it has closed.
        string dead;
        using (var closed = new LoopbackHttpServer())
        {
            dead = closed.Url("cover.jpg");
        }

        Assert.Null(covers.For(303, dead));
        Assert.NotNull(covers.For(404, _server.Url("show/cover.jpg")));
    }
}
