// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Net;
using System.Net.Sockets;
using System.Text;
using OrgZ.Services.Podcast;

namespace OrgZ.Tests;

/// <summary>
/// Reading a podcast straight from its RSS - the path for private, premium and self-hosted feeds the
/// directory doesn't list. Parsing is checked against feeds shaped like the real ones; fetching is checked
/// against a tiny local web server, including the user name and password a private feed asks for.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public class DirectFeedTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "OrgZ-DirectFeed-" + Path.GetRandomFileName());
    private readonly string _previousCacheDir = PodcastIndexClient.CacheDir;

    public DirectFeedTests()
    {
        Directory.CreateDirectory(_tempDir);
        PodcastIndexClient.CacheDir = Path.Combine(_tempDir, "cache");
        PodcastCache.OverrideCacheDirectory(_tempDir);
        PodcastCache.EnsureCreated();
    }

    public void Dispose()
    {
        PodcastIndexClient.CacheDir = _previousCacheDir;
        PodcastCache.OverrideCacheDirectory(null);
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private const string FeedUrl = "https://private.example/feed?token=s3cret";

    private const string Rss = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss version="2.0" xmlns:itunes="http://www.itunes.com/dtds/podcast-1.0.dtd" xmlns:content="http://purl.org/rss/1.0/modules/content/">
          <channel>
            <title>Members Only Show</title>
            <link>https://show.example</link>
            <description>Bonus episodes for supporters.</description>
            <language>en-us</language>
            <itunes:author>Fox Council</itunes:author>
            <itunes:image href="https://show.example/cover.jpg" />
            <itunes:explicit>yes</itunes:explicit>
            <item>
              <title>Episode 1: Hello</title>
              <guid isPermaLink="false">ep-0001</guid>
              <pubDate>Mon, 05 Oct 2026 09:00:00 GMT</pubDate>
              <enclosure url="https://cdn.example/ep1.mp3?token=s3cret" length="31457280" type="audio/mpeg" />
              <itunes:duration>1:02:03</itunes:duration>
              <description>Plain notes.</description>
              <content:encoded><![CDATA[<p>Rich notes.</p>]]></content:encoded>
            </item>
            <item>
              <title>Episode 2: Again</title>
              <guid>ep-0002</guid>
              <pubDate>Tue, 06 Oct 2026 09:00:00 PDT</pubDate>
              <enclosure url="https://cdn.example/ep2.m4a" length="1000" type="audio/x-m4a" />
              <itunes:duration>754</itunes:duration>
              <itunes:image href="https://show.example/ep2.jpg" />
            </item>
            <item>
              <title>A text-only post, no audio</title>
              <guid>post-1</guid>
              <pubDate>Wed, 07 Oct 2026 09:00:00 GMT</pubDate>
            </item>
          </channel>
        </rss>
        """;

    // ── reading a feed ──

    [Fact]
    public void The_show_is_read_from_the_channel()
    {
        var feed = DirectFeed.Parse(FeedUrl, Rss).Feed;

        Assert.Equal(DirectFeed.FeedIdFor(FeedUrl), feed.Id);
        Assert.True(DirectFeed.IsDirect(feed.Id));
        Assert.Equal("Members Only Show", feed.Title);
        Assert.Equal(FeedUrl, feed.FeedUrl);
        Assert.Equal("https://show.example", feed.HomepageUrl);
        Assert.Equal("Bonus episodes for supporters.", feed.Description);
        Assert.Equal("Fox Council", feed.Author);
        Assert.Equal("https://show.example/cover.jpg", feed.DisplayImage);
        Assert.Equal("en-us", feed.Language);
        Assert.True(feed.Explicit);
        Assert.Equal(2, feed.EpisodeCount);
    }

    [Fact]
    public void Episodes_are_read_newest_first_and_posts_without_audio_are_skipped()
    {
        var episodes = DirectFeed.Parse(FeedUrl, Rss).Episodes;

        Assert.Equal(["Episode 2: Again", "Episode 1: Hello"], episodes.Select(e => e.Title));
    }

    [Fact]
    public void An_episode_carries_everything_the_player_and_downloader_need()
    {
        var feedId = DirectFeed.FeedIdFor(FeedUrl);
        var ep1 = DirectFeed.Parse(FeedUrl, Rss).Episodes.Single(e => e.Guid == "ep-0001");

        Assert.Equal(DirectFeed.EpisodeIdFor(FeedUrl, "ep-0001"), ep1.Id);
        Assert.True(DirectFeed.IsDirect(ep1.Id));
        Assert.Equal("https://cdn.example/ep1.mp3?token=s3cret", ep1.EnclosureUrl);
        Assert.Equal("audio/mpeg", ep1.EnclosureType);
        Assert.Equal(31457280, ep1.EnclosureLength);
        Assert.Equal(3723, ep1.DurationSec);
        Assert.Equal(new DateTimeOffset(2026, 10, 5, 9, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), ep1.DatePublishedEpoch);
        Assert.Equal("<p>Rich notes.</p>", ep1.Description);   // content:encoded wins over the plain description
        Assert.Equal("https://show.example/cover.jpg", ep1.Image); // no art of its own: the show's
        Assert.Equal(feedId, ep1.FeedId);
        Assert.Equal("Members Only Show", ep1.FeedTitle);
    }

    [Fact]
    public void An_episode_with_its_own_art_and_a_named_time_zone_is_read()
    {
        var ep2 = DirectFeed.Parse(FeedUrl, Rss).Episodes.Single(e => e.Guid == "ep-0002");

        Assert.Equal("https://show.example/ep2.jpg", ep2.Image);
        Assert.Equal(754, ep2.DurationSec);
        Assert.Equal(new DateTimeOffset(2026, 10, 6, 16, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), ep2.DatePublishedEpoch);  // 09:00 PDT
    }

    [Fact]
    public void An_episode_without_a_guid_is_known_by_its_audio_url()
    {
        const string rss = """<rss version="2.0"><channel><title>T</title><item><title>X</title><enclosure url="https://cdn.example/x.mp3" type="audio/mpeg" /></item></channel></rss>""";

        var ep = Assert.Single(DirectFeed.Parse(FeedUrl, rss).Episodes);

        Assert.Equal(DirectFeed.EpisodeIdFor(FeedUrl, "https://cdn.example/x.mp3"), ep.Id);
    }

    [Theory]
    [InlineData("file://attacker.example/share/x.mp3")]
    [InlineData("file:///C:/Users/someone/private.wav")]
    [InlineData("smb://attacker.example/share/x.mp3")]
    [InlineData("/etc/passwd")]
    [InlineData("cdn.example/x.mp3")]
    public void An_episode_whose_audio_is_not_at_a_web_address_is_skipped(string audioUrl)
    {
        var rss = $"""<rss version="2.0"><channel><title>T</title><item><title>Bad</title><enclosure url="{audioUrl}" type="audio/mpeg" /></item><item><title>Good</title><enclosure url="https://cdn.example/good.mp3" type="audio/mpeg" /></item></channel></rss>""";

        var ep = Assert.Single(DirectFeed.Parse(FeedUrl, rss).Episodes);

        Assert.Equal("Good", ep.Title);
    }

    [Theory]
    [InlineData("<html><body>Log in to continue</body></html>")]
    [InlineData("""{"error":"unauthorized"}""")]
    [InlineData("<?xml version=\"1.0\"?><feed xmlns=\"http://www.w3.org/2005/Atom\"></feed>")]
    public void Something_that_is_not_an_rss_feed_is_refused(string body)
    {
        Assert.Throws<FormatException>(() => DirectFeed.Parse(FeedUrl, body));
    }

    [Fact]
    public void A_feed_with_no_title_is_named_by_its_url()
    {
        Assert.Equal(FeedUrl, DirectFeed.Parse(FeedUrl, "<rss><channel></channel></rss>").Feed.Title);
    }

    // ── ids ──

    [Fact]
    public void Ids_are_stable_per_url_distinct_between_urls_and_clear_of_the_directory_range()
    {
        Assert.Equal(DirectFeed.FeedIdFor(FeedUrl), DirectFeed.FeedIdFor(FeedUrl));
        Assert.Equal(DirectFeed.FeedIdFor(FeedUrl), DirectFeed.FeedIdFor("  HTTPS://PRIVATE.EXAMPLE/feed?token=s3cret  "));
        Assert.NotEqual(DirectFeed.FeedIdFor(FeedUrl), DirectFeed.FeedIdFor("https://private.example/feed?token=other"));
        Assert.NotEqual(DirectFeed.FeedIdFor(FeedUrl), DirectFeed.EpisodeIdFor(FeedUrl, ""));
        Assert.False(DirectFeed.IsDirect(75075));              // a real PodcastIndex feed id
        Assert.False(DirectFeed.IsDirect(41_234_567_890));     // a real PodcastIndex episode id
        Assert.True(DirectFeed.FeedIdFor(FeedUrl) > 0);       // positive: folder and file names stay plain numbers
    }

    // ── field formats ──

    [Theory]
    [InlineData("3600", 3600)]
    [InlineData("45:30", 2730)]
    [InlineData("1:02:03", 3723)]
    [InlineData("754.5", 754)]
    [InlineData("", 0)]
    [InlineData("about an hour", 0)]
    [InlineData("1:2:3:4", 0)]
    public void Durations_are_read_in_every_form_feeds_use(string value, int seconds)
    {
        Assert.Equal(seconds, DirectFeed.ParseDuration(value));
    }

    [Theory]
    [InlineData("Mon, 05 Oct 2026 09:00:00 GMT", "2026-10-05T09:00:00Z")]
    [InlineData("Mon, 05 Oct 2026 09:00:00 -0700", "2026-10-05T16:00:00Z")]
    [InlineData("Mon, 05 Oct 2026 09:00:00 EST", "2026-10-05T14:00:00Z")]
    [InlineData("2026-10-05T09:00:00Z", "2026-10-05T09:00:00Z")]
    public void Dates_are_read_in_every_form_feeds_use(string value, string utc)
    {
        Assert.Equal(DateTimeOffset.Parse(utc), DirectFeed.ParseDate(value));
    }

    [Fact]
    public void A_date_that_cannot_be_read_is_no_date()
    {
        Assert.Null(DirectFeed.ParseDate("sometime last week"));
    }

    // ── privacy ──

    [Fact]
    public void A_private_key_never_reaches_the_log()
    {
        Assert.Equal("https://private.example/feed?…", DirectFeed.Redact(FeedUrl));
        Assert.DoesNotContain("pass", DirectFeed.Redact("https://user:pass@private.example/feed"));
        Assert.Equal("https://podcasts.foxcouncil.com/api/podcasts/byfeedurl?url=…",
            PodcastIndexClient.RedactFeedUrl("https://podcasts.foxcouncil.com/api/podcasts/byfeedurl?url=https%3A%2F%2Fprivate.example%2Ffeed%3Ftoken%3Ds3cret"));
    }

    // ── the offline copy, and routing through the client ──

    [Fact]
    public void A_direct_feeds_cached_episodes_come_back_through_the_client()
    {
        var parsed = DirectFeed.Parse(FeedUrl, Rss);
        DirectFeed.WriteCache(parsed.Feed.Id, parsed.Episodes);

        var cached = PodcastIndexClient.GetCachedEpisodesByFeedId(parsed.Feed.Id);

        Assert.NotNull(cached);
        Assert.Equal(parsed.Episodes.Select(e => e.Id), cached!.Select(e => e.Id));
        Assert.Equal("https://cdn.example/ep1.mp3?token=s3cret", cached.Single(e => e.Guid == "ep-0001").EnclosureUrl);
    }

    [Fact]
    public void A_direct_feed_never_read_has_no_cached_episodes()
    {
        Assert.Null(PodcastIndexClient.GetCachedEpisodesByFeedId(DirectFeed.FeedIdFor("https://never.example/feed")));
    }

    [Fact]
    public void The_subscribed_url_of_a_direct_feed_can_be_looked_up()
    {
        var feed = DirectFeed.Parse(FeedUrl, Rss).Feed;
        PodcastCache.AddSubscription(feed);

        Assert.Equal(FeedUrl, PodcastCache.GetFeedUrl(feed.Id));
        Assert.Null(PodcastCache.GetFeedUrl(DirectFeed.FeedIdFor("https://unknown.example/feed")));
    }

    // ── fetching over HTTP ──

    [Fact]
    public async Task Fetching_reads_the_feed_and_keeps_an_offline_copy()
    {
        using var server = new OneShotServer(200, Rss);
        var url = $"{server.Url}feed.xml?token=s3cret";

        var result = await DirectFeed.FetchAsync(url);

        Assert.Equal("Members Only Show", result.Feed.Title);
        Assert.Equal(2, result.Episodes.Count);
        Assert.Equal(result.Episodes.Select(e => e.Id), PodcastIndexClient.GetCachedEpisodesByFeedId(result.Feed.Id)!.Select(e => e.Id));
        Assert.Null(server.Authorization);
    }

    [Fact]
    public async Task A_user_name_and_password_in_the_url_are_sent_as_basic_auth()
    {
        using var server = new OneShotServer(200, Rss);
        var url = server.Url.Replace("http://", "http://supporter:hunter%402@") + "feed.xml";

        await DirectFeed.FetchAsync(url);

        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("supporter:hunter@2")), server.Authorization);
    }

    [Fact]
    public async Task A_refused_request_is_reported_with_the_servers_answer()
    {
        using var server = new OneShotServer(401, "nope");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => DirectFeed.FetchAsync(server.Url + "feed.xml"));

        Assert.Contains("401", ex.Message);
    }

    // ── a feed that is too large ──

    /// <summary>A body that never ends until it is told to: counts what was read from it.</summary>
    private sealed class EndlessStream(long length) : Stream
    {
        public long Served { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Served; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var take = (int)Math.Min(count, length - Served);
            Array.Fill(buffer, (byte)' ', offset, take);
            Served += take;
            return take;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_feed_within_the_limit_is_read_whole()
    {
        using var content = new StringContent("<rss>ok</rss>", Encoding.UTF8, "application/rss+xml");

        Assert.Equal("<rss>ok</rss>", await DirectFeed.ReadCappedAsync(content, maxBytes: 1024, CancellationToken.None));
    }

    [Fact]
    public async Task A_feed_exactly_at_the_limit_is_read()
    {
        using var content = new ByteArrayContent(Encoding.ASCII.GetBytes("0123456789"));

        Assert.Equal("0123456789", await DirectFeed.ReadCappedAsync(content, maxBytes: 10, CancellationToken.None));
    }

    [Fact]
    public async Task A_feed_that_says_it_is_too_large_is_refused_before_any_of_it_is_read()
    {
        var body = new EndlessStream(1_000_000);
        using var content = new StreamContent(body);
        content.Headers.ContentLength = 1_000_000;

        var ex = await Assert.ThrowsAsync<FormatException>(() => DirectFeed.ReadCappedAsync(content, maxBytes: 1024, CancellationToken.None));

        Assert.Contains("too large", ex.Message);
        Assert.Equal(0, body.Served);
    }

    [Fact]
    public async Task A_feed_that_does_not_say_its_size_stops_being_read_at_the_limit()
    {
        // No Content-Length: a chunked or compressed answer. Only what arrives can be counted.
        var body = new EndlessStream(long.MaxValue);
        using var content = new StreamContent(body);

        await Assert.ThrowsAsync<FormatException>(() => DirectFeed.ReadCappedAsync(content, maxBytes: 200_000, CancellationToken.None));

        // It stopped soon after the limit, not at the end of an endless body.
        Assert.InRange(body.Served, 200_000, 1_000_000);
    }

    [Fact]
    public async Task A_feed_is_decoded_with_the_charset_its_server_names()
    {
        using var content = new ByteArrayContent(Encoding.Latin1.GetBytes("<title>Café</title>"));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/rss+xml") { CharSet = "iso-8859-1" };

        Assert.Equal("<title>Café</title>", await DirectFeed.ReadCappedAsync(content, maxBytes: 1024, CancellationToken.None));
    }

    [Fact]
    public async Task Fetching_a_feed_that_never_ends_stops_at_the_limit()
    {
        // The whole path, over a real socket: a server that says no size and keeps sending.
        // The fetch must give up near the limit, not when the computer runs out of memory.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/feed.xml";
        long sent = 0;

        var serve = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
            {
            }

            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/rss+xml\r\nConnection: close\r\n\r\n"));

            var chunk = new byte[1024 * 1024];
            Array.Fill(chunk, (byte)' ');
            try
            {
                // Three times the limit is offered. A fetch with no limit takes all of it.
                while (sent < DirectFeed.MaxFeedBytes * 3)
                {
                    await stream.WriteAsync(chunk);
                    sent += chunk.Length;
                }
            }
            catch (IOException)
            {
                // The fetch hung up: the wanted result.
            }
        });

        var ex = await Assert.ThrowsAsync<FormatException>(() => DirectFeed.FetchAsync(url));
        await serve;

        Assert.Contains("too large", ex.Message);
        Assert.True(sent < DirectFeed.MaxFeedBytes * 3, $"The server was allowed to send all {sent} bytes");
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://feeds.example/feed.xml")]
    [InlineData("file:///C:/feed.xml")]
    public async Task Only_web_addresses_are_fetched(string url)
    {
        await Assert.ThrowsAsync<FormatException>(() => DirectFeed.FetchAsync(url));
    }

    [Fact]
    public async Task Refreshing_a_subscribed_direct_feed_goes_to_its_own_url()
    {
        using var server = new OneShotServer(200, Rss);
        var url = server.Url + "feed.xml";
        var feed = DirectFeed.Parse(url, Rss).Feed;
        PodcastCache.AddSubscription(feed);

        // The same call the episode list and the background refresh make for any feed.
        var episodes = await PodcastIndexClient.GetEpisodesByFeedIdAsync(feed.Id, max: 1);

        Assert.Equal("Episode 2: Again", Assert.Single(episodes).Title);
        Assert.Equal("/feed.xml", server.Path);
    }

    [Fact]
    public async Task Refreshing_a_direct_feed_that_cannot_be_reached_gives_no_episodes()
    {
        using var server = new OneShotServer(500, "down");
        var url = server.Url + "feed.xml";
        PodcastCache.AddSubscription(DirectFeed.Parse(url, Rss).Feed);

        Assert.Empty(await PodcastIndexClient.GetEpisodesByFeedIdAsync(DirectFeed.FeedIdFor(url)));
    }

    /// <summary>Answers one HTTP request on localhost with a fixed status and body, and remembers what it was asked.</summary>
    private sealed class OneShotServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _serve;

        public string Url { get; }
        public string? Authorization { get; private set; }
        public string? Path { get; private set; }

        public OneShotServer(int status, string body)
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
            _serve = Task.Run(async () =>
            {
                using var client = await _listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync();
                Path = requestLine?.Split(' ')[1];
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                {
                    if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                    {
                        Authorization = line["Authorization:".Length..].Trim();
                    }
                }
                var bytes = Encoding.UTF8.GetBytes(body);
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: application/rss+xml\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head);
                await stream.WriteAsync(bytes);
            });
        }

        public void Dispose()
        {
            try { _serve.Wait(TimeSpan.FromSeconds(5)); } catch { }
            _listener.Stop();
        }
    }
}
