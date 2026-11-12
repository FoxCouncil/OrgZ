// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Serilog;

namespace OrgZ.Services;

/// <summary>
/// The show covers one podcast sync downloads to temp files, so each can be drawn into the
/// device's artwork database. One file per show, fetched the first time the show is asked
/// for. Every file is deleted when the sync is over: nothing reads them after that, and a
/// sync used to leave one behind for each show each time it ran.
/// </summary>
internal sealed class ShowArtFiles : IDisposable
{
    private static readonly ILogger _log = Logging.For("ShowArtFiles");

    private readonly Lock _gate = new();
    private readonly Dictionary<long, string?> _byFeed = [];

    /// <summary>
    /// The cover file for a show, or null when the show has no cover or the download failed.
    /// A failure is remembered as well, so a show without a cover is asked for once.
    /// </summary>
    public string? For(long feedId, string? imageUrl)
    {
        lock (_gate)
        {
            if (!_byFeed.TryGetValue(feedId, out var path))
            {
                path = ArtworkSource.DownloadShowArtToTempFile(imageUrl);
                _byFeed[feedId] = path;
            }

            return path;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var path in _byFeed.Values)
            {
                if (path is null)
                {
                    continue;
                }

                try
                {
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log.Debug(ex, "Could not delete the temp cover {Path}", path);
                }
            }

            _byFeed.Clear();
        }
    }
}
