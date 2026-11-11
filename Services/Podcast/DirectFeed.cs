// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using OrgZ.Models;
using Serilog;

namespace OrgZ.Services.Podcast;

/// <summary>
/// Podcasts read straight from their own RSS feed, for the feeds the PodcastIndex directory doesn't list:
/// private and premium feeds (Patreon, Supercast, anything with a token in its URL), self-hosted feeds, and
/// shows too new to be indexed. The feed's URL is the only thing it has, so its id and its episodes' ids are
/// derived from that URL, in a range far above any directory id - the two kinds can never collide, and
/// everything keyed by id (download folders, file names, settings) works the same for both.
/// </summary>
public static class DirectFeed
{
    private static readonly ILogger _log = Logging.For("DirectFeed");

    /// <summary>Ids at or above this are direct feeds and their episodes. PodcastIndex ids are far below it.</summary>
    public const long IdBase = 8_000_000_000_000_000_000L;

    private const long IdSpan = 1_000_000_000_000_000_000L;

    private static readonly HttpClient Http = Web.Create(TimeSpan.FromSeconds(30));

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private static readonly XNamespace Itunes = "http://www.itunes.com/dtds/podcast-1.0.dtd";
    private static readonly XNamespace Content = "http://purl.org/rss/1.0/modules/content/";

    /// <summary>A feed as read from its RSS: the show, and its episodes newest first.</summary>
    public sealed record Result(PodcastFeed Feed, List<PodcastEpisode> Episodes);

    public static bool IsDirect(long id) => id >= IdBase;

    /// <summary>The id a direct feed is known by: stable for its URL (scheme and host case aside).</summary>
    public static long FeedIdFor(string feedUrl) => IdFor("feed\n" + Normalize(feedUrl));

    /// <summary>An episode's id: its feed plus its guid (or, lacking one, its audio URL).</summary>
    public static long EpisodeIdFor(string feedUrl, string episodeKey) => IdFor("episode\n" + Normalize(feedUrl) + "\n" + episodeKey);

    private static long IdFor(string text)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text));
        var value = BitConverter.ToUInt64(hash, 0) % (ulong)IdSpan;
        return IdBase + (long)value;
    }

    private static string Normalize(string url)
    {
        var trimmed = url.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            ? uri.GetComponents(UriComponents.AbsoluteUri, UriFormat.UriEscaped)
            : trimmed;
    }

    /// <summary>The URL with any user name, password or query removed - private feeds carry their key there,
    /// and it has no business in a log.</summary>
    public static string Redact(string url)
        => Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            ? uri.GetComponents(UriComponents.Scheme | UriComponents.Host | UriComponents.Port | UriComponents.Path, UriFormat.UriEscaped) + (string.IsNullOrEmpty(uri.Query) ? "" : "?…")
            : "(not a URL)";

    /// <summary>
    /// Downloads and reads the feed at <paramref name="feedUrl"/>, and keeps its episodes for offline use.
    /// A user name and password in the URL (<c>https://user:pass@host/feed</c>) are sent as HTTP Basic auth,
    /// which is how many private feeds are protected. Throws when the feed can't be fetched or isn't RSS.
    /// </summary>
    public static async Task<Result> FetchAsync(string feedUrl, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(feedUrl.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new FormatException("That isn't a web address.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(uri.UserInfo))));
        }

        // Headers only: the body is read below, and no more of it than a feed can be.
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"The server answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        }
        var xml = await ReadCappedAsync(response.Content, MaxFeedBytes, ct);

        var result = Parse(feedUrl.Trim(), xml);
        WriteCache(result.Feed.Id, result.Episodes);
        _log.Information("Read {Count} episode(s) of \"{Title}\" from {Url}", result.Episodes.Count, result.Feed.Title, Redact(feedUrl));
        return result;
    }

    /// <summary>
    /// The most a feed may be. The largest real feeds (thousands of episodes with full show notes) are a few
    /// tens of megabytes. The address is whatever the person pasted, and the server behind it decides how
    /// much to send, so without a limit one feed can fill this computer's memory.
    /// </summary>
    internal const long MaxFeedBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Reads a response body as text, and stops when it is larger than <paramref name="maxBytes"/>. The size
    /// is counted after decompression, as it arrives: a server's own claim about the size is refused when it
    /// is too large and not believed when it is small. Throws <see cref="FormatException"/> when the limit is passed.
    /// </summary>
    internal static async Task<string> ReadCappedAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is long declared && declared > maxBytes)
        {
            throw new FormatException("That feed is too large to read.");
        }

        using var body = new MemoryStream();
        await using (var stream = await content.ReadAsStreamAsync(ct))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                if (body.Length + read > maxBytes)
                {
                    throw new FormatException("That feed is too large to read.");
                }

                body.Write(buffer, 0, read);
            }
        }

        // The text is decoded the way the framework does it for a whole response: the charset the server
        // named, else a byte-order mark, else UTF-8.
        using var text = new ByteArrayContent(body.GetBuffer(), 0, (int)body.Length);
        text.Headers.ContentType = content.Headers.ContentType;
        return await text.ReadAsStringAsync(ct);
    }

    /// <summary>
    /// Reads an RSS podcast feed. Items without audio (no enclosure) are skipped - there is nothing to play.
    /// So are items whose audio is not at an http or https address.
    /// Throws <see cref="FormatException"/> when the document isn't an RSS feed.
    /// </summary>
    public static Result Parse(string feedUrl, string xml)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new FormatException("That address didn't return a feed.", ex);
        }

        var channel = doc.Root?.Element("channel") ?? throw new FormatException("That address didn't return a podcast feed.");
        var feedId = FeedIdFor(feedUrl);
        var showTitle = Text(channel.Element("title")) ?? feedUrl;
        var showImage = channel.Element(Itunes + "image")?.Attribute("href")?.Value?.Trim()
            ?? Text(channel.Element("image")?.Element("url"));

        var episodes = new List<PodcastEpisode>();
        foreach (var item in channel.Elements("item"))
        {
            var enclosure = item.Element("enclosure");
            var audioUrl = enclosure?.Attribute("url")?.Value?.Trim();
            if (string.IsNullOrEmpty(audioUrl))
            {
                continue;
            }

            // Audio that is not at a web address is not an episode OrgZ can play or download.
            if (!EpisodeSource.IsStreamable(audioUrl))
            {
                _log.Warning("Skipping an episode of {Url}: its audio is not at an http or https address", Redact(feedUrl));
                continue;
            }

            var guid = Text(item.Element("guid"));
            var published = ParseDate(Text(item.Element("pubDate")));
            episodes.Add(new PodcastEpisode
            {
                Id                  = EpisodeIdFor(feedUrl, guid ?? audioUrl),
                Title               = Text(item.Element("title")) ?? Text(item.Element(Itunes + "title")) ?? "Untitled",
                Description         = Text(item.Element(Content + "encoded")) ?? Text(item.Element("description")) ?? Text(item.Element(Itunes + "summary")),
                Guid                = guid,
                DatePublishedEpoch  = published?.ToUnixTimeSeconds() ?? 0,
                DatePublishedPretty = published?.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture),
                EnclosureUrl        = audioUrl,
                EnclosureType       = enclosure!.Attribute("type")?.Value,
                EnclosureLength     = long.TryParse(enclosure.Attribute("length")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var length) && length > 0 ? length : 0,
                DurationSec         = ParseDuration(Text(item.Element(Itunes + "duration"))),
                Explicit            = IsYes(Text(item.Element(Itunes + "explicit"))) ? 1 : 0,
                Image               = item.Element(Itunes + "image")?.Attribute("href")?.Value?.Trim() ?? showImage,
                FeedId              = feedId,
                FeedTitle           = showTitle,
            });
        }
        episodes.Sort((a, b) => b.DatePublishedEpoch.CompareTo(a.DatePublishedEpoch));

        var feed = new PodcastFeed
        {
            Id           = feedId,
            Title        = showTitle,
            FeedUrl      = feedUrl,
            HomepageUrl  = Text(channel.Element("link")),
            Description  = Text(channel.Element("description")) ?? Text(channel.Element(Itunes + "summary")),
            Author       = Text(channel.Element(Itunes + "author")) ?? Text(channel.Element("managingEditor")) ?? Text(channel.Element(Itunes + "owner")?.Element(Itunes + "name")),
            Image        = showImage,
            Artwork      = showImage,
            Language     = Text(channel.Element("language")),
            Explicit     = IsYes(Text(channel.Element(Itunes + "explicit"))),
            EpisodeCount = episodes.Count,
            NewestItemEpoch = episodes.Count > 0 ? episodes[0].DatePublishedEpoch : 0,
        };
        return new Result(feed, episodes);
    }

    // ── the offline copy ──

    private static string CachePath(long feedId) => Path.Combine(PodcastIndexClient.CacheDir, $"direct-{feedId}.json");

    /// <summary>Keeps a direct feed's episodes so the device sync and retention can work offline.</summary>
    public static void WriteCache(long feedId, List<PodcastEpisode> episodes)
    {
        try
        {
            Directory.CreateDirectory(PodcastIndexClient.CacheDir);
            File.WriteAllText(CachePath(feedId), JsonSerializer.Serialize(episodes, JsonOpts));
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Couldn't keep an offline copy of direct feed {Id}", feedId);
        }
    }

    /// <summary>A direct feed's episodes as last read, or null when it has never been read.</summary>
    public static List<PodcastEpisode>? ReadCache(long feedId)
    {
        try
        {
            var path = CachePath(feedId);
            return File.Exists(path) ? JsonSerializer.Deserialize<List<PodcastEpisode>>(File.ReadAllText(path), JsonOpts) : null;
        }
        catch
        {
            return null;   // a corrupt copy is no copy
        }
    }

    /// <summary>The newest <paramref name="max"/> episodes of a subscribed direct feed, read fresh; empty when it
    /// can't be read (the callers fall back to the offline copy).</summary>
    public static async Task<List<PodcastEpisode>> GetEpisodesAsync(long feedId, int max, CancellationToken ct)
    {
        var url = PodcastCache.GetFeedUrl(feedId);
        if (string.IsNullOrWhiteSpace(url))
        {
            return [];
        }
        try
        {
            return (await FetchAsync(url, ct)).Episodes.Take(max).ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warning("Couldn't read direct feed {Url}: {Message}", Redact(url), ex.Message);
            return [];
        }
    }

    // ── RSS field readers ──

    private static string? Text(XElement? element)
    {
        var value = element?.Value?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static bool IsYes(string? value) => value is not null && (value.Equals("yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("explicit", StringComparison.OrdinalIgnoreCase));

    /// <summary>itunes:duration: seconds ("3600"), "mm:ss" or "hh:mm:ss". Zero when it can't be read.</summary>
    internal static int ParseDuration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }
        var parts = value.Trim().Split(':');
        int total = 0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n < 0)
            {
                return 0;
            }
            total = total * 60 + (int)n;
        }
        return parts.Length <= 3 ? total : 0;
    }

    /// <summary>RSS dates are RFC 822 ("Tue, 07 Oct 2026 09:00:00 GMT", or with "-0700"/"PDT"); some feeds use ISO 8601.</summary>
    internal static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var v = value.Trim();
        if (DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }

        // Named US zones aren't understood by the parser; swap them for their offsets and try again.
        foreach (var (zone, offset) in new[] { ("EST", "-0500"), ("EDT", "-0400"), ("CST", "-0600"), ("CDT", "-0500"), ("MST", "-0700"), ("MDT", "-0600"), ("PST", "-0800"), ("PDT", "-0700"), ("UT", "+0000"), ("Z", "+0000") })
        {
            if (v.EndsWith(" " + zone, StringComparison.OrdinalIgnoreCase))
            {
                var swapped = v[..^zone.Length] + offset;
                if (DateTimeOffset.TryParse(swapped, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out parsed))
                {
                    return parsed;
                }
            }
        }
        return null;
    }
}
