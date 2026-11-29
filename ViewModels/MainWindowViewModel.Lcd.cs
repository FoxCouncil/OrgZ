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

/// <summary>The LCD: its pages, the busy page for long work and for downloads, and Cancel.</summary>
internal partial class MainWindowViewModel : ObservableObject, IDisposable
{
    // Rip-in-progress LCD state. iTunes-style: while a rip is running the
    // now-playing LCD swaps to show "Importing 'Track'", a progress bar, and
    // a "Time remaining: 0:15 (8.5×)" readout. Cleared on completion. Long device
    // operations (import, scan, burn) reuse this same page via BeginLcdBusy/EndLcdBusy.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLcdCycleButton))]
    [NotifyPropertyChangedFor(nameof(BusyIndeterminate))]
    private bool _isBusy;

    [ObservableProperty] private string _busyTitle = string.Empty;
    [ObservableProperty] private string _busyDetail = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BusyIndeterminate))]
    private double _busyPercent;

    /// <summary>
    /// True while busy but with no determinate progress yet - drives the LCD's barber-pole
    /// (indeterminate) animation so there's immediate motion instead of an empty bar. The moment a
    /// real percent lands, the bar switches to a determinate fill.
    /// </summary>
    public bool BusyIndeterminate => IsBusy && BusyPercent <= 0;

    // Active rip's cancellation source. The Cancel X on the LCD's rip page
    // trips this; CdRipService respects the token between sector reads, so the
    // current sector finishes and the loop exits cleanly.
    private CancellationTokenSource? _ripCts;

    // Active burn's cancellation source. The same LCD Cancel X trips this - a burn
    // reuses the rip page (IsBusy), so the one button cancels whichever is running.
    // Only the transcode phase observes it: once sectors are being written the CTS is
    // torn down and _burnWritePhase raised, because cancelling a half-written disc
    // just makes a coaster - the burn always runs to completion (on every platform).
    private CancellationTokenSource? _burnCts;

    // True while the drive is actually writing sectors (or simulating a test write).
    // Lets the Cancel X answer honestly instead of pretending a started disc stopped.
    private bool _burnWritePhase;

    // Device-sync cancellation, one scope per device - the same LCD Cancel X trips them all. A
    // scope is made by the OUTERMOST sync gesture on a device and reused by the syncs nested in
    // it (see BeginSyncScope), so one press stops the whole gesture: the in-flight transcode/copy
    // aborts, its torn output is deleted, and no half-added track joins the view.
    private readonly Helpers.DeviceSyncScopes _deviceSyncScopes = new();

    [RelayCommand]
    private void CancelRip()
    {
        if (_burnWritePhase)
        {
            UpdateMainStatus("Burn in progress — a started disc must be finished.");
        }

        _ripCts?.Cancel();
        _burnCts?.Cancel();
        _deviceSyncScopes.CancelAll();
    }

    // LCD "pages": the now-playing display has multiple modes the user cycles
    // through with the left-chevron button. Playback (track info + scrubber)
    // and Vu (FFT bars) are always available; Rip joins them only while a rip
    // is in flight. Auto-snap to Rip when one starts so the user sees it
    // immediately; snap back to Playback when it ends.
    public enum LcdPage { Playback, Vu, Busy }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLcdPlayback), nameof(IsLcdVu), nameof(IsLcdBusy), nameof(IsLcdPlaybackIdle), nameof(IsLcdPlaybackActive))]
    private LcdPage _currentLcdPage = LcdPage.Playback;

    public bool IsLcdPlayback => CurrentLcdPage == LcdPage.Playback;

    public bool IsLcdVu => CurrentLcdPage == LcdPage.Vu;

    public bool IsLcdBusy => CurrentLcdPage == LcdPage.Busy;

    private IReadOnlyList<LcdPage> AvailableLcdPages
    {
        get
        {
            var pages = new List<LcdPage> { LcdPage.Playback, LcdPage.Vu };
            if (IsBusy) pages.Add(LcdPage.Busy);
            return pages;
        }
    }

    // Show the cycle arrows whenever there's more than one page to flip between.
    // Idle playback (nothing playing) normally hides them - but an in-progress
    // activity like a rip is itself a cyclable screen, so keep the arrows then.
    public bool ShowLcdCycleButton => AvailableLcdPages.Count > 1 && (!IsLcdIdle || IsBusy);

    [RelayCommand]
    private void CycleLcdPage()
    {
        var pages = AvailableLcdPages;
        int i = 0;
        for (; i < pages.Count; i++)
        {
            if (pages[i] == CurrentLcdPage) break;
        }
        CurrentLcdPage = pages[(i + 1) % pages.Count];
    }

    partial void OnIsBusyChanged(bool value)
    {
        if (value)
        {
            CurrentLcdPage = LcdPage.Busy;
        }
        else if (CurrentLcdPage == LcdPage.Busy)
        {
            CurrentLcdPage = LcdPage.Playback;
        }
    }

    // -- LCD progress for long device/disc operations --------------------------------
    // These borrow the rip's LCD page (IsBusy + BusyTitle/BusyDetail/BusyPercent) so an
    // import, burn, or device scan reads the same as a rip ("Adding ...", "Scanning ...").
    // Pair Begin/End; all marshal to the UI thread so callers can drive them from a
    // background scan. (Single-slot: a second op started mid-rip would share the page.)

    /// <summary>"1 track", "3 tracks" - regular English plural for user-facing counts.</summary>
    private static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? string.Empty : "s")}";

    private void BeginLcdBusy(string title, string detail = "")
    {
        UI(() =>
        {
            BusyTitle = title;
            BusyDetail = detail;
            BusyPercent = 0;
            IsBusy = true;
        });
    }

    private void SetLcdBusy(string detail, double? percent = null)
    {
        UI(() =>
        {
            BusyDetail = detail;
            if (percent is { } p)
            {
                BusyPercent = p;
            }
        });
    }

    private void EndLcdBusy()
    {
        UI(() =>
        {
            IsBusy = false;
            BusyTitle = string.Empty;
            BusyDetail = string.Empty;
            BusyPercent = 0;
        });
    }

    // Podcast downloads surfaced on the LCD busy display. Touched only on the UI thread (the
    // download service's background events are marshalled through UI()). _downloadOwnsLcd
    // keeps downloads from clobbering an in-progress rip/import that already owns the display.
    private readonly Dictionary<long, (string Title, double Fraction)> _activeDownloads = new();

    private bool _downloadOwnsLcd;

    private void OnPodcastDownloadStarted(Models.PodcastEpisode ep)
        => UpsertDownload(ep.Id, ep.Title ?? string.Empty, 0);

    private void OnPodcastDownloadProgress(Services.Podcast.DownloadProgress p)
        => UpsertDownload(p.EpisodeId, p.Title, p.Fraction);

    /// <summary>
    /// Records a download's progress and claims the busy LCD on the first one. Started and
    /// Progress were the same twelve lines apart from which tuple they wrote - so the
    /// LCD-ownership rule existed twice and could drift on one path only.
    /// </summary>
    private void UpsertDownload(long episodeId, string title, double fraction)
    {
        var wasIdle = _activeDownloads.Count == 0;
        _activeDownloads[episodeId] = (title, fraction);

        if (wasIdle && !IsBusy)
        {
            _downloadOwnsLcd = true;
            BeginLcdBusy("Downloading");
        }

        if (_downloadOwnsLcd)
        {
            UpdateDownloadLcd();
        }
    }

    private void OnPodcastDownloadFinished(long episodeId)
    {
        _activeDownloads.Remove(episodeId);
        if (_activeDownloads.Count == 0)
        {
            if (_downloadOwnsLcd)
            {
                _downloadOwnsLcd = false;
                EndLcdBusy();
            }
        }
        else if (_downloadOwnsLcd)
        {
            UpdateDownloadLcd();
        }
    }

    private void UpdateDownloadLcd()
    {
        if (_activeDownloads.Count == 0)
        {
            return;
        }
        var avg = _activeDownloads.Values.Average(v => v.Fraction);
        var detail = _activeDownloads.Count == 1
            ? _activeDownloads.Values.First().Title
            : $"{_activeDownloads.Count} episodes";
        SetLcdBusy(detail, avg);
    }
}
