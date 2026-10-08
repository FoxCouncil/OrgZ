// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Models;
using OrgZ.Services.Podcast;
using OrgZ.ViewModels;

namespace OrgZ.Tests;

/// <summary>
/// Subscribing from the Subscriptions view: Add RSS Feed, Import OPML and Export OPML, end to end through
/// the view model and the subscription store. The PodcastIndex lookup is replaced with a fake directory so
/// every outcome - found, not listed, already subscribed - is exercised without the network. The store is
/// redirected to a temp directory so the real library is never touched.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public class PodcastSubscribeTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "OrgZ-PodcastSubscribe-" + Path.GetRandomFileName());

    /// <summary>The fake directory: feed URL -> what PodcastIndex knows about it.</summary>
    private readonly Dictionary<string, PodcastFeed> _directory = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every URL the view model asked the directory about, in order.</summary>
    private readonly List<string> _lookups = [];

    public PodcastSubscribeTests()
    {
        Directory.CreateDirectory(_tempDir);
        PodcastCache.OverrideCacheDirectory(_tempDir);
        PodcastCache.EnsureCreated();
    }

    public void Dispose()
    {
        PodcastCache.OverrideCacheDirectory(null);
        try { if (Directory.Exists(_tempDir)) { Directory.Delete(_tempDir, recursive: true); } } catch { }
    }

    private PodcastFeed Listed(long id, string title, string url)
    {
        var feed = new PodcastFeed { Id = id, Title = title, FeedUrl = url, Author = "Someone" };
        _directory[url] = feed;
        return feed;
    }

    private PodcastsViewModel ViewModel()
    {
        var vm = new PodcastsViewModel
        {
            FeedLookup = (url, _) =>
            {
                _lookups.Add(url);
                return Task.FromResult(_directory.GetValueOrDefault(url));
            },
        };
        vm.ReloadSubscriptions();   // drop the designer's sample tiles; start from the (empty) store
        return vm;
    }

    private static string Opml(params string[] feedUrls) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <opml version="2.0">
          <head><title>subs</title></head>
          <body>
            {string.Join("\n    ", feedUrls.Select((u, i) => $"<outline type=\"rss\" text=\"Show {i}\" xmlUrl=\"{u}\" />"))}
          </body>
        </opml>
        """;

    // ── Add RSS Feed ──

    [Fact]
    public async Task Adding_a_listed_feed_subscribes_to_it()
    {
        Listed(101, "Radiolab", "https://feeds.example/radiolab.xml");
        var vm = ViewModel();

        await vm.AddByRssUrlAsync("https://feeds.example/radiolab.xml");

        Assert.True(PodcastCache.IsSubscribed(101));
        var sub = Assert.Single(vm.Subscriptions);
        Assert.Equal("Radiolab", sub.Title);
        Assert.Equal("https://feeds.example/radiolab.xml", sub.FeedUrl);
        Assert.Equal("Subscribed to “Radiolab”.", vm.SubscriptionsStatus);
        Assert.True(vm.HasSubscriptions);
    }

    [Fact]
    public async Task A_feed_the_directory_does_not_know_is_refused_and_nothing_is_stored()
    {
        var vm = ViewModel();

        await vm.AddByRssUrlAsync("https://private.example/patreon-feed?token=abc");

        Assert.Empty(PodcastCache.GetSubscriptions());
        Assert.Empty(vm.Subscriptions);
        Assert.Equal("That RSS URL isn't in the PodcastIndex directory.", vm.SubscriptionsStatus);
    }

    [Fact]
    public async Task A_directory_answer_without_an_id_counts_as_not_listed()
    {
        _directory["https://feeds.example/zero.xml"] = new PodcastFeed { Id = 0, Title = "Ghost" };
        var vm = ViewModel();

        await vm.AddByRssUrlAsync("https://feeds.example/zero.xml");

        Assert.Empty(PodcastCache.GetSubscriptions());
        Assert.Equal("That RSS URL isn't in the PodcastIndex directory.", vm.SubscriptionsStatus);
    }

    [Fact]
    public async Task Adding_the_same_feed_twice_keeps_one_subscription()
    {
        Listed(101, "Radiolab", "https://feeds.example/radiolab.xml");
        var vm = ViewModel();

        await vm.AddByRssUrlAsync("https://feeds.example/radiolab.xml");
        await vm.AddByRssUrlAsync("https://feeds.example/radiolab.xml");

        Assert.Single(PodcastCache.GetSubscriptions());
        Assert.Single(vm.Subscriptions);
        Assert.Equal("Subscribed to “Radiolab”.", vm.SubscriptionsStatus);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_url_does_nothing_and_asks_nobody(string? url)
    {
        var vm = ViewModel();

        await vm.AddByRssUrlAsync(url);

        Assert.Empty(_lookups);
        Assert.Empty(PodcastCache.GetSubscriptions());
        Assert.Null(vm.SubscriptionsStatus);
    }

    [Fact]
    public async Task Each_added_feed_joins_the_list_without_disturbing_the_others()
    {
        Listed(101, "Radiolab", "https://feeds.example/radiolab.xml");
        Listed(202, "99% Invisible", "https://feeds.example/99pi.xml");
        var vm = ViewModel();

        await vm.AddByRssUrlAsync("https://feeds.example/radiolab.xml");
        await vm.AddByRssUrlAsync("https://feeds.example/99pi.xml");

        Assert.Equal([101L, 202L], PodcastCache.GetSubscriptions().Select(s => s.FeedId).OrderBy(id => id));
        Assert.Equal(2, vm.Subscriptions.Count);
    }

    // ── Import OPML ──

    [Fact]
    public async Task Importing_subscribes_to_every_listed_feed_and_counts_the_rest()
    {
        Listed(101, "Radiolab", "https://feeds.example/radiolab.xml");
        Listed(202, "99% Invisible", "https://feeds.example/99pi.xml");
        Listed(303, "Already Mine", "https://feeds.example/mine.xml");
        PodcastCache.AddSubscription(_directory["https://feeds.example/mine.xml"]);
        var vm = ViewModel();

        await vm.ImportOpmlAsync(Opml(
            "https://feeds.example/radiolab.xml",
            "https://feeds.example/99pi.xml",
            "https://feeds.example/mine.xml",
            "https://private.example/unlisted.xml"));

        Assert.Equal([101L, 202L, 303L], PodcastCache.GetSubscriptions().Select(s => s.FeedId).OrderBy(id => id));
        Assert.Equal(3, vm.Subscriptions.Count);
        Assert.Equal("Imported 2 feed(s), 1 already subscribed, 1 not in the directory.", vm.SubscriptionsStatus);
    }

    [Fact]
    public async Task Importing_only_new_feeds_reports_just_the_count()
    {
        Listed(101, "Radiolab", "https://feeds.example/radiolab.xml");
        var vm = ViewModel();

        await vm.ImportOpmlAsync(Opml("https://feeds.example/radiolab.xml"));

        Assert.Equal("Imported 1 feed(s).", vm.SubscriptionsStatus);
        Assert.True(PodcastCache.IsSubscribed(101));
    }

    [Fact]
    public async Task Importing_the_same_file_twice_adds_nothing_the_second_time()
    {
        Listed(101, "Radiolab", "https://feeds.example/radiolab.xml");
        var vm = ViewModel();
        var opml = Opml("https://feeds.example/radiolab.xml");

        await vm.ImportOpmlAsync(opml);
        await vm.ImportOpmlAsync(opml);

        Assert.Single(PodcastCache.GetSubscriptions());
        Assert.Equal("Imported 0 feed(s), 1 already subscribed.", vm.SubscriptionsStatus);
    }

    [Fact]
    public async Task A_url_listed_twice_in_the_file_is_looked_up_once()
    {
        Listed(101, "Radiolab", "https://feeds.example/radiolab.xml");
        var vm = ViewModel();

        await vm.ImportOpmlAsync(Opml("https://feeds.example/radiolab.xml", "HTTPS://FEEDS.EXAMPLE/radiolab.xml"));

        Assert.Single(_lookups);
        Assert.Single(PodcastCache.GetSubscriptions());
    }

    [Fact]
    public async Task A_file_that_is_not_xml_is_refused_without_changing_anything()
    {
        var vm = ViewModel();

        await vm.ImportOpmlAsync("this is not an opml file");

        Assert.StartsWith("Couldn't read that OPML:", vm.SubscriptionsStatus);
        Assert.Empty(_lookups);
        Assert.Empty(PodcastCache.GetSubscriptions());
    }

    [Fact]
    public async Task A_file_with_no_feeds_says_so()
    {
        var vm = ViewModel();

        await vm.ImportOpmlAsync("""<?xml version="1.0"?><opml version="2.0"><body><outline text="Folder only" /></body></opml>""");

        Assert.Equal("No feeds found in that OPML.", vm.SubscriptionsStatus);
        Assert.Empty(_lookups);
    }

    [Fact]
    public async Task A_file_whose_feeds_are_all_unlisted_imports_nothing()
    {
        var vm = ViewModel();

        await vm.ImportOpmlAsync(Opml("https://private.example/a.xml", "https://private.example/b.xml"));

        Assert.Empty(PodcastCache.GetSubscriptions());
        Assert.Equal("Imported 0 feed(s), 2 not in the directory.", vm.SubscriptionsStatus);
    }

    // ── Export OPML ──

    [Fact]
    public async Task Export_lists_every_subscription_and_reads_back_as_the_same_feeds()
    {
        Listed(101, "Radiolab", "https://feeds.example/radiolab.xml");
        Listed(202, "99% Invisible", "https://feeds.example/99pi.xml");
        var vm = ViewModel();
        await vm.AddByRssUrlAsync("https://feeds.example/radiolab.xml");
        await vm.AddByRssUrlAsync("https://feeds.example/99pi.xml");

        var exported = vm.ExportOpml();

        Assert.Equal(
            ["https://feeds.example/99pi.xml", "https://feeds.example/radiolab.xml"],
            OrgZ.Services.Podcast.Opml.ParseFeedUrls(exported).OrderBy(u => u, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Exported_then_imported_into_an_empty_library_restores_the_subscriptions()
    {
        Listed(101, "Radiolab", "https://feeds.example/radiolab.xml");
        Listed(202, "99% Invisible", "https://feeds.example/99pi.xml");
        var vm = ViewModel();
        await vm.AddByRssUrlAsync("https://feeds.example/radiolab.xml");
        await vm.AddByRssUrlAsync("https://feeds.example/99pi.xml");
        var exported = vm.ExportOpml();

        PodcastCache.RemoveSubscription(101);
        PodcastCache.RemoveSubscription(202);
        Assert.Empty(PodcastCache.GetSubscriptions());

        await vm.ImportOpmlAsync(exported);

        Assert.Equal([101L, 202L], PodcastCache.GetSubscriptions().Select(s => s.FeedId).OrderBy(id => id));
        Assert.Equal("Imported 2 feed(s).", vm.SubscriptionsStatus);
    }

    [Fact]
    public void Exporting_with_no_subscriptions_gives_an_opml_with_no_feeds()
    {
        var vm = ViewModel();

        Assert.Empty(OrgZ.Services.Podcast.Opml.ParseFeedUrls(vm.ExportOpml()));
    }

    // ── what the directory sends back ──

    [Fact]
    public void A_lookup_answer_with_a_single_feed_is_read()
    {
        const string json = """{"status":"true","feed":{"id":75075,"title":"Radiolab","url":"https://feeds.example/radiolab.xml"}}""";

        var feed = PodcastIndexClient.ParseFeedLookup(json);

        Assert.NotNull(feed);
        Assert.Equal(75075, feed!.Id);
        Assert.Equal("Radiolab", feed.Title);
        Assert.Equal("https://feeds.example/radiolab.xml", feed.FeedUrl);
    }

    [Fact]
    public void A_lookup_answer_with_a_feeds_list_is_read()
    {
        const string json = """{"status":"true","feeds":[{"id":0,"title":"Empty slot"},{"id":75075,"title":"Radiolab"}],"count":2}""";

        var feed = PodcastIndexClient.ParseFeedLookup(json);

        Assert.Equal(75075, feed?.Id);
    }

    [Theory]
    [InlineData("""{"status":"true","feed":[]}""")]
    [InlineData("""{"status":"false","description":"Feed url not found."}""")]
    [InlineData("""{"status":"true","feed":{"id":0}}""")]
    [InlineData("""{"status":"true","feeds":[],"count":0}""")]
    public void A_lookup_answer_without_a_real_feed_is_nothing(string json)
    {
        Assert.Null(PodcastIndexClient.ParseFeedLookup(json));
    }

    [Fact]
    public void Numbers_sent_as_strings_do_not_break_the_lookup()
    {
        const string json = """{"status":"true","feed":{"id":"75075","title":"Radiolab","episodeCount":"512"}}""";

        Assert.Equal(75075, PodcastIndexClient.ParseFeedLookup(json)?.Id);
    }
}
