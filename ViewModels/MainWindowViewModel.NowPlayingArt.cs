// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using LibVLCSharp.Shared;
using OrgZ.Services.Audiobooks;
using OrgZ.Services.DeviceHelper;
using System.Net.Http;
using Serilog;

namespace OrgZ.ViewModels;

/// <summary>The picture of what plays: a share track, a podcast, a station, and a radio track.</summary>
internal partial class MainWindowViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// Pulls a shared track's cover from the sharing host and shows it if that track is
    /// still the one playing. A miss is silent - plenty of files have no art, and a
    /// missing cover is not an error worth telling anyone about.
    /// </summary>
    private async Task LoadShareArtAsync(MediaItem file, int epoch)
    {
        if (Services.Sharing.ShareDiscovery.ArtUrlFor(file) is not { } url)
        {
            return;
        }

        var bytes = await Services.Sharing.ShareDiscovery.FetchArtAsync(url);
        if (bytes is null || bytes.Length == 0)
        {
            return;
        }

        UI(() =>
        {
            // The track can have changed while the art was in flight - never repaint
            // the cover of a track that stopped playing.
            if (epoch != _playbackEpoch || !ReferenceEquals(CurrentPlayingItem, file))
            {
                return;
            }

            CurrentAlbumArt = ArtworkSource.BitmapFromBytes(bytes);
            PushNowPlaying(new NowPlayingMetadata(file.Title, file.Artist, file.Album, Duration: file.Duration, ArtBytes: bytes));
        });
    }

    private async Task LoadPodcastArtAsync(string url, Models.PodcastEpisode episode, Models.PodcastFeed feed)
    {
        try
        {
            var bytes = Helpers.ImageDecoder.EnsureRasterBytes(await ArtworkSource.Http.GetByteArrayAsync(url));
            var bitmap = ArtworkSource.BitmapFromBytes(bytes);
            if (bitmap == null) return;
            UI(() =>
            {
                // Only assign if this episode is still the one playing -- the
                // user may have hopped to a different episode while we were
                // downloading the artwork.
                if (_currentPodcastStream is { } ps && ps.Episode.Id == episode.Id)
                {
                    CurrentAlbumArt = bitmap;
                    _nowPlaying?.SetArtwork(ArtworkSource.ToOsArtworkBytes(bitmap, bytes));
                }
            });
        }
        catch
        {
            // Best-effort -- if the image host is down or the URL is bad, the
            // LCD just stays with the music-note placeholder.
        }
    }

    // The tuned station's favicon, kept for the life of the station: it's the art floor
    // radio falls back to whenever the current track carries no artwork of its own.
    private Bitmap? _stationArtBitmap;

    private byte[]? _stationArtBytes;

    // The art bytes CURRENTLY on the OS now-playing surface for radio - station favicon
    // or a per-track cover, whichever is showing. An ICY title update rebuilds the whole
    // SMTC entry, and without carrying this the thumbnail is dropped every time the song
    // changes: the art flashed in on tune-in, then vanished on the first "now playing".
    private byte[]? _currentRadioArtBytes;

    private async Task LoadFaviconAsync(string url)
    {
        try
        {
            // SVG station logos become PNG bytes here, so the bitmap decode below AND the
            // OS now-playing surfaces (SMTC/macOS) all receive something they can render.
            var bytes = Helpers.ImageDecoder.EnsureRasterBytes(await ArtworkSource.Http.GetByteArrayAsync(url));
            var bitmap = ArtworkSource.BitmapFromBytes(bytes);
            if (bitmap != null)
            {
                // PNG-normalized for the OS surface; the raw favicon can be a format WIC
                // won't decode even though Skia just did (that's why the app showed it).
                var osBytes = ArtworkSource.ToOsArtworkBytes(bitmap, bytes);
                UI(() =>
                {
                    _stationArtBitmap = bitmap;
                    _stationArtBytes = osBytes;
                    // A per-track cover may have landed before the favicon finished
                    // downloading - never stomp real track art with the station logo.
                    if (_radioTrackArtActive)
                    {
                        return;
                    }
                    // Don't dispose - Avalonia's ref-counted bitmap lifecycle handles cleanup.
                    // Explicit Dispose() while a render pass is in flight causes ObjectDisposedException.
                    CurrentAlbumArt = bitmap;
                    // The now-playing widgets only learn the artwork once the favicon
                    // download finishes - push it to the current track's cover.
                    _currentRadioArtBytes = osBytes;
                    _nowPlaying?.SetArtwork(osBytes);
                });
            }
        }
        catch
        {
            // Favicon unavailable, keep default icon
        }
    }

    // True while the art slot shows a per-track cover instead of the station favicon -
    // lets a late-finishing favicon download know not to stomp real track art.
    private bool _radioTrackArtActive;

    /// <summary>Radio LCD back to station identity (the tune-in look): name + tags, station art pushed to SMTC. UI thread only; art slot reverts separately via <see cref="LoadRadioTrackArtAsync"/>(null).</summary>
    private void RestoreStationBranding()
    {
        if (CurrentStation is not { } station)
        {
            return;
        }
        CurrentTrackLine1 = station.Title ?? "Unknown Station";
        CurrentTrackLine2 = FormatTags(station.Tags);
        _currentRadioArtBytes = _stationArtBytes;
        PushNowPlaying(new NowPlayingMetadata(station.Title, station.Tags, "Internet Radio", ArtUri: station.FaviconUrl, ArtBytes: _stationArtBytes));
    }

    /// <summary>
    /// Per-track radio artwork from the stream's metadata channel (iHeart EXTINF art URL,
    /// or VLC's own file:// art-cache path for streams with embedded pictures). An empty
    /// or missing URL means the current track has none - revert to the station favicon,
    /// which is always the fallback. Art is decoration: every failure lands on the favicon.
    /// </summary>
    private async Task LoadRadioTrackArtAsync(string? url)
    {
        var epoch = _playbackEpoch;

        if (string.IsNullOrWhiteSpace(url))
        {
            _radioTrackArtActive = false;
            CurrentAlbumArt = _stationArtBitmap;
            _currentRadioArtBytes = _stationArtBytes;
            PushNowPlaying(new NowPlayingMetadata(CurrentTrackLine1, CurrentTrackLine2, CurrentStation?.Title, ArtUri: CurrentStation?.FaviconUrl, ArtBytes: _stationArtBytes));
            return;
        }

        try
        {
            // iHeart's catalog URLs arrive with a small fit() baked in (typically 200×200),
            // but the ops parameter is server-side resizable - ask for a size worthy of the
            // art slot instead of upscaling a thumbnail.
            if (url.Contains("i.iheart.com/", StringComparison.OrdinalIgnoreCase))
            {
                url = System.Text.RegularExpressions.Regex.Replace(url, @"fit\(\d+,\d+\)", "fit(600,600)");
            }

            // VLC's art cache hands us file:// URLs; the session's injected URLs are http(s).
            var raw = url.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                ? await System.IO.File.ReadAllBytesAsync(new Uri(url).LocalPath)
                : await ArtworkSource.Http.GetByteArrayAsync(url);
            var bytes = Helpers.ImageDecoder.EnsureRasterBytes(raw);
            var bitmap = ArtworkSource.BitmapFromBytes(bytes);
            if (bitmap == null)
            {
                return;
            }
            UI(() =>
            {
                // The fetch raced a station switch - this cover belongs to the old epoch.
                if (epoch != _playbackEpoch)
                {
                    return;
                }
                _radioTrackArtActive = true;
                // Don't dispose - Avalonia's ref-counted bitmap lifecycle handles cleanup.
                CurrentAlbumArt = bitmap;
                var osBytes = ArtworkSource.ToOsArtworkBytes(bitmap, bytes);
                _currentRadioArtBytes = osBytes;
                PushNowPlaying(new NowPlayingMetadata(CurrentTrackLine1, CurrentTrackLine2, CurrentStation?.Title, ArtUri: CurrentStation?.FaviconUrl, ArtBytes: osBytes));
            });
        }
        catch
        {
            // Track art unavailable - the favicon (or whatever is showing) stands.
        }
    }
}
