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

/// <summary>Podcast episodes: play a download or a stream.</summary>
internal partial class MainWindowViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// Set by <see cref="PlayPodcastEpisodeStream"/> while a podcast stream is
    /// active. Used as the "I'm a podcast right now" signal in MediaChanged
    /// (so it doesn't overwrite the LCD with music metadata) and ButtonPlayPause
    /// (so the user can actually pause / resume). Podcasts don't use the
    /// PlaybackContext system, so this is the source of truth.
    /// </summary>
    private (Models.PodcastFeed Feed, Models.PodcastEpisode Episode)? _currentPodcastStream;

    // Follows redirects ourselves so VLC gets the final URL. Podcast hosts stack
    // tracking/prefix redirects (pdst.fm -> pscrb.fm -> mgln.ai -> CDN); libvlc
    // caps redirects low and aborts with "too many redirections" - silently, in
    // native code - so those episodes never played. HttpClient walks the chain
    // (up to 20 hops) and we hand VLC the resolved URL, which it opens directly.
    private static readonly HttpClient _podcastRedirectResolver = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 20,
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private static async Task<string> ResolvePodcastUrlAsync(string url)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            // Same browser UA the playback path uses - some CDNs vary their
            // redirect target by User-Agent.
            req.Headers.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            // ResponseHeadersRead so we don't download the audio body - we only
            // need the final RequestUri after the handler followed the chain.
            using var resp = await _podcastRedirectResolver.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            var final = resp.RequestMessage?.RequestUri?.ToString();
            if (!string.IsNullOrWhiteSpace(final) && !string.Equals(final, url, StringComparison.Ordinal))
            {
                // If the chain ends in a per-request *signed* CDN URL (CloudFront/Akamai/
                // Triton token), DON'T hand VLC the one we just fetched - those are often
                // single-use or request-bound, so our resolve GET "spends" it and VLC's
                // open of the same URL is rejected (this is exactly how BBC's
                // open.live.bbc.co.uk -> tritondigital chain behaves). Instead give VLC the
                // original short-redirect URL and let it mint its own fresh signed URL - it
                // follows redirects fine for short chains and uses the same browser UA we
                // set on the media. Long tracking-prefix chains end in plain, reusable CDN
                // URLs that VLC can't walk itself, so those we still hand over resolved.
                if (LooksSigned(final))
                {
                    _log.Information("Podcast resolves to a signed CDN URL; letting VLC follow {Original} itself", url);
                    return url;
                }
                _log.Information("Resolved podcast redirects: {Original} -> {Final}", url, final);
                return final;
            }
            return url;
        }
        catch (Exception ex)
        {
            // Resolution is best-effort - fall back to the original URL and let
            // VLC try directly (it may still work for short chains).
            _log.Warning(ex, "Podcast URL redirect resolve failed; using original {Url}", url);
            return url;
        }
    }

    /// <summary>
    /// True when a URL carries a per-request signature/token (CloudFront, Akamai, Triton) -
    /// re-opening the same URL after we've already fetched it is likely to be rejected.
    /// </summary>
    private static bool LooksSigned(string url) =>
        url.Contains("Signature=", StringComparison.OrdinalIgnoreCase)
        || url.Contains("Key-Pair-Id=", StringComparison.OrdinalIgnoreCase)
        || url.Contains("X-Amz-Signature", StringComparison.OrdinalIgnoreCase)
        || url.Contains("hdnea=", StringComparison.OrdinalIgnoreCase)
        || url.Contains("hdnts=", StringComparison.OrdinalIgnoreCase)
        || url.Contains("__token__", StringComparison.OrdinalIgnoreCase);

    internal void PlayPodcastEpisode(Models.PodcastFeed feed, Models.PodcastEpisode episode, string? localPath = null)
    {
        EnsurePlaybackReady();
        if (_player == null)
        {
            _log.Warning("PlayPodcastEpisode: player not initialized");
            return;
        }

        if (Services.Podcast.EpisodeSource.Choose(localPath, episode.EnclosureUrl, File.Exists) is not { } choice)
        {
            _log.Warning("PlayPodcastEpisode: episode {Id} has no playable source", episode.Id);
            return;
        }
        var rawSource = choice.Source;
        bool isLocal = choice.IsLocal;

        // Bump the playback epoch up front and capture it: if the user starts something else
        // while a streamed episode is still resolving, the resolve sees a newer epoch and
        // bails instead of hijacking whatever's now playing.
        int epoch = NewPlaybackEpoch();

        // Switch the UI to this episode immediately so a double-click registers - even a
        // streamed episode whose redirect chain is still resolving shows its title, feed,
        // art and a loading state right away.
        ShowPodcastSwitching(feed, episode, rawSource, isLocal);

        if (isLocal)
        {
            StartPodcastPlayback(feed, episode, rawSource, isLocal: true, epoch);
            return;
        }

        // Streamed: resolve the redirect chain off the UI thread, then start VLC.
        FireAndForget(ResolveAndStreamPodcastAsync(feed, episode, rawSource, epoch), "podcast stream start");
    }

    /// <summary>
    /// Immediate visual switch to a podcast episode - title, feed, art, now-playing
    /// metadata and a loading state - so a double-click registers before a streamed
    /// episode's redirect chain has resolved. <see cref="StartPodcastPlayback"/> then
    /// hands the (resolved) source to libvlc.
    /// </summary>
    private void ShowPodcastSwitching(Models.PodcastFeed feed, Models.PodcastEpisode episode, string source, bool isLocal)
    {
        UI(() =>
        {
            // Switch like any other media: stop whatever's playing right now and reset the
            // transport (BeginPlayback seeds the 0:00 time tiles + loading state) so the old
            // audio doesn't keep going while a streamed episode's redirect chain resolves.
            // Suppress that Stop()'s Stopped event so the barber pole runs continuously from
            // here until the new episode's audio starts, instead of blinking off.
            if (_player is { } p && p.State is VLCState.Opening or VLCState.Buffering or VLCState.Playing or VLCState.Paused)
            {
                _suppressStoppedLoadingClear = true;
                p.Stop();
            }
            BeginPlayback(showLoading: !isLocal);

            _currentPodcastStream = (feed, episode);
            _playbackContext?.Release();
            _playbackContext = null;

            CurrentAlbumArt = null;
            CurrentTrackLine1 = episode.Title ?? string.Empty;
            CurrentTrackLine2 = feed.Title ?? string.Empty;
            UpdateMainStatus(isLocal ? $"Playing: {episode.Title}" : $"Loading: {episode.Title}");

            SelectedItem = new MediaItem
            {
                Id        = $"podcast:{episode.Id}",
                Kind      = MediaKind.Podcast,
                Source    = "podcast",
                Title     = episode.Title,
                Artist    = feed.Title,
                StreamUrl = isLocal ? null : episode.EnclosureUrl,
                FilePath  = isLocal ? source : null,
            };

            PushNowPlaying(new NowPlayingMetadata(episode.Title, feed.Title, "Podcast", ArtUri: episode.Image ?? feed.DisplayImage));

            var artUrl = !string.IsNullOrWhiteSpace(episode.Image) ? episode.Image : feed.DisplayImage;
            if (!string.IsNullOrWhiteSpace(artUrl))
            {
                Helpers.TaskObserver.FireAndForget(LoadPodcastArtAsync(artUrl, episode, feed), "podcast art");
            }
        });
    }

    private async Task ResolveAndStreamPodcastAsync(Models.PodcastFeed feed, Models.PodcastEpisode episode, string url, int epoch)
    {
        var resolved = await ResolvePodcastUrlAsync(url);
        StartPodcastPlayback(feed, episode, resolved, isLocal: false, epoch);
    }

    private void StartPodcastPlayback(Models.PodcastFeed feed, Models.PodcastEpisode episode, string source, bool isLocal, int epoch)
    {
        _log.Information("Playing podcast episode {Id} '{Title}' [{Mode}] from {Source}",
            episode.Id, episode.Title, isLocal ? "local" : "stream", source);

        UI(() =>
        {
            // A newer playback started while this (streamed) episode was resolving - don't
            // hijack whatever the user moved on to. Checked here, in the same UI dispatch as
            // the libvlc Play, so there's no gap with the epoch bump on the new playback.
            if (epoch != _playbackEpoch)
            {
                _log.Debug("Podcast playback superseded (epoch {Epoch} != current {Current}); not starting {Id}",
                    epoch, _playbackEpoch, episode.Id);
                return;
            }

            // The UI already switched to this episode in ShowPodcastSwitching. For a stream
            // we now have the resolved source, so move the status off "Loading...".
            if (!isLocal)
            {
                UpdateMainStatus($"Streaming: {episode.Title}");
            }

            // LCD time labels stay blank until the first PCM buffer reaches the audio tap --
            // BeginPlayback clears them and the MediaChanged podcast branch seeds the API
            // duration once playback is under way (libvlc's measured value taking priority).

            try
            {
                lock (_playbackSwitchLock)
                {
                    var previousRadio = TakeRadioStream();
                    var previousMedia = _currentMedia;
                    var previousHandler = _currentMediaMetaHandler;
                    _currentMediaMetaHandler = null;

                    _currentMedia = isLocal
                        ? new Media(_vlc, source, FromType.FromPath)
                        : new Media(_vlc, source, FromType.FromLocation);
                    SetupNormalization(null);   // podcast episode: no ReplayGain tag, plays unmodified

                    if (!isLocal)
                    {
                        // Streamed only: podcasts have Content-Length so we omit
                        // :http-continuous (a live-stream option). Network caching
                        // and reconnect still help on flaky CDN edges.
                        _currentMedia.AddOption($":network-caching={StreamingBufferMs(3000)}");
                        _currentMedia.AddOption(":http-reconnect");
                        // Force a standard browser UA -- libvlc's default
                        // ("VLC/3.x LibVLC/3.x") gets blocked or fingerprinted
                        // differently by some CDNs (Simplecast / Megaphone),
                        // which can manifest as redirects libvlc won't follow.
                        _currentMedia.AddOption(":http-user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                    }

                    IsSeekEnabled = true;
                    // Streamed episodes hit the network; downloaded ones are local files.
                    BeginPlayback(showLoading: !isLocal);
                    // Resume where the listener left off (set after BeginPlayback so its
                    // reset doesn't clear it; applied once audio actually starts). Skip if
                    // finished or barely started.
                    var savedPos = Services.Podcast.PodcastCache.GetListenPosition(episode.Id);
                    _pendingResumeMs = savedPos is { } sp && !sp.Completed && sp.PositionMs > 10000 ? sp.PositionMs : null;
                    _lastPodcastSaveMs = _pendingResumeMs ?? 0;
                    if (!_player.Play(_currentMedia))
                    {
                        _log.Error("libvlc Play returned false for episode {Id}", episode.Id);
                    }
                    DeferDispose(previousMedia, previousHandler, previousRadio);
                }
            }
            catch (Exception ex)
            {
                _log.Error(ex, "PlayPodcastEpisode: libvlc Play failed for episode {Id}", episode.Id);
            }

            try
            {
                Services.Podcast.PodcastCache.RecordPlay(feed, episode);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "RecordPlay failed for episode {Id}", episode.Id);
            }
        });
    }

    // Back-compat alias: existing callers may still use the older name.
    internal void PlayPodcastEpisodeStream(Models.PodcastFeed feed, Models.PodcastEpisode episode)
        => PlayPodcastEpisode(feed, episode);
}
