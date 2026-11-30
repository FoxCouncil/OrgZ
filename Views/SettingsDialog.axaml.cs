// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using OrgZ.Services.DeviceHelper;
using OrgZ.Services.Podcast;
using OrgZ.ViewModels;

namespace OrgZ.Views;

public partial class SettingsDialog : Window
{
    private string _pendingFolderPath;
    private readonly List<MediaItem> _allItems;
    private readonly ServicesTabModel _services;

    public bool FolderChanged { get; private set; }
    public bool SettingsReset { get; private set; }

    /// <summary>For the designer and for pictures: no library, no service.</summary>
    public SettingsDialog() : this([], DeviceHelperClient.None) { }

    public SettingsDialog(List<MediaItem> allItems, DeviceHelperClient serviceClient)
    {
        InitializeComponent();

        _pendingFolderPath = App.FolderPath;
        _allItems = allItems;
        _services = new ServicesTabModel(serviceClient);

        WindowSizeTracker.Track(this, "Settings");

        LoadSettings();
        PopulateStats();
    }

    private void LoadSettings()
    {
        var saved = Preferences.Load();

        // General
        FolderPathText.Text = string.IsNullOrEmpty(App.FolderPath) ? "(No folder selected)" : App.FolderPath;

        // Same feature, per-platform vocabulary: Windows trays, macOS menu-bars,
        // Linux notification-areas.
        MinimizeToTrayCheck.Content = OperatingSystem.IsMacOS()
            ? "Keep running in the menu bar on close"
            : OperatingSystem.IsLinux()
                ? "Minimize to notification area on close"
                : "Minimize to system tray on close";
        MinimizeToTrayCheck.IsChecked = saved.MinimizeToTray;
        RememberLastTrackCheck.IsChecked = saved.RememberLastTrack;

        BadFormatShowCheck.IsChecked = saved.BadFormatShowInSidebar;
        BadFormatNoTitleCheck.IsChecked = saved.BadFormatNoTitle;
        BadFormatNoArtistCheck.IsChecked = saved.BadFormatNoArtist;
        BadFormatNoYearCheck.IsChecked = saved.BadFormatNoYear;
        BadFormatNoAlbumArtCheck.IsChecked = saved.BadFormatNoAlbumArt;
        BadFormatLossyCheck.IsChecked = saved.BadFormatLossyFormats;

        // Playback
        BufferSizeCombo.SelectedIndex = Preferences.IndexIn(Preferences.BufferSizes, saved.StreamingBufferSize, 1);

        ShuffleSongRadio.IsChecked = saved.ShuffleBy == ShuffleBy.Song;
        ShuffleAlbumRadio.IsChecked = saved.ShuffleBy == ShuffleBy.Album;

        AutoAdvanceCheck.IsChecked = saved.AutoAdvance;
        NormalizeVolumeCheck.IsChecked = saved.NormalizeVolume;

        // Playback → Mini-Player
        MiniPlayerModeReplace.IsChecked = saved.MiniPlayerMode == MiniPlayerMode.Replace;
        MiniPlayerModeSideBySide.IsChecked = saved.MiniPlayerMode == MiniPlayerMode.SideBySide;

        // Burning
        BurnAudioGapInput.Value = (decimal)saved.BurnAudioGapSeconds;
        BurnCdTextCheck.IsChecked = saved.BurnCdText;

        // Services
        ShareNameInput.Text = saved.SharingName;
        // Seeded from settings so the box is not blank during the service probe, which corrects
        // it. RefreshServiceStatusAsync re-reads the share, so no second probe here.
        ShareEnabledCheck.IsChecked = saved.SharingEnabled;

        // No "Disc burning" row: a burn always survives the GUI (the service or the elevated
        // helper process owns the write), and stopping one mid-write would only ruin the disc.
        ServiceKeepSyncCheck.IsChecked = saved.KeepAliveIPodSync;
        ServiceKeepSharingCheck.IsChecked = saved.KeepAliveSharing;

        // Development shows the whole card up front. Release starts hidden and the probe
        // decides: with nothing installed the card comes back as an Install-only affordance,
        // because sharing (and every silent privileged operation) needs the helper and this
        // is the only place in the app that can obtain it.
        ServiceLifecycleCard.IsVisible = ServicesTabModel.ShowServiceLifecycle;

        // Observed, not discarded: this now runs for real users, not just DEBUG, and it spawns
        // sc/launchctl/systemctl. A throw on that path would otherwise surface as an
        // unobserved TaskException on the finalizer thread rather than in the log.
        Helpers.TaskObserver.FireAndForget(RefreshServiceStatusAsync(), "service status probe");

        BurnDataFormatCombo.SelectedIndex = Preferences.IndexIn(Preferences.BurnDataFormats, saved.BurnDataFormat, 0);
        BurnLossyQualityCombo.SelectedIndex = Preferences.IndexIn(Preferences.BurnLossyQualities, saved.BurnLossyQualityKbps, 2);

        // Disc images live inside the library at {library}/.disc-images - not user-configurable.
        BurnImageFolderText.Text = string.IsNullOrEmpty(_pendingFolderPath)
            ? "(Set a music library folder first)"
            : Path.Combine(_pendingFolderPath, ".disc-images");

        // Podcasts
        LoadPodcastSettings(saved);
        LoadPodcastStorage();

        // Advanced
        // From the one locator, not worked out again here: the label names the file in use.
        DatabasePathText.Text = LibraryDb.FilePath;
        SettingsPathText.Text = Settings.GetSettingsFilePath();
    }

    private void LoadPodcastSettings(Preferences saved)
    {
        PodcastCheckIntervalCombo.SelectedIndex = Preferences.IndexIn(Preferences.PodcastCheckIntervals, saved.PodcastCheckInterval, 1);
        PodcastNewEpisodeActionCombo.SelectedIndex = Preferences.IndexIn(Preferences.PodcastNewEpisodeActions, saved.PodcastNewEpisodeAction, 1);
        PodcastKeepCombo.SelectedIndex = Preferences.IndexIn(Preferences.PodcastKeepPolicies, saved.PodcastKeep, 0);

        UpdatePodcastNextCheckText();
        PodcastCheckIntervalCombo.SelectionChanged += (_, _) => UpdatePodcastNextCheckText();
    }

    private void UpdatePodcastNextCheckText()
    {
        PodcastNextCheckText.Text = PodcastCheckIntervalCombo.SelectedItem is ComboBoxItem item
            ? PodcastSettings.DescribeNextCheck(item.Tag as string ?? "", DateTime.Now)
            : "";
    }

    private void LoadPodcastStorage()
    {
        var dir = PodcastSettings.DownloadDir(App.FolderPath);
        PodcastDownloadPathText.Text = dir ?? "(No library folder set)";

        // Sizing the folder walks the disk, so compute it off the UI thread.
        PodcastSpaceUsedText.Text = "Space used: calculating…";
        var root = App.FolderPath;
        _ = Task.Run(() =>
        {
            var bytes = PodcastSettings.DownloadBytes(root);
            Dispatcher.UIThread.Post(() =>
                PodcastSpaceUsedText.Text = $"Space used: {PodcastSettings.FormatBytes(bytes)}");
        });
    }

    private void OpenPodcastFolderButton_Click(object? sender, RoutedEventArgs e)
    {
        var dir = PodcastSettings.DownloadDir(App.FolderPath);
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
        }
        catch
        {
            // No file manager available / sandboxed - nothing actionable.
        }
    }

    private void ClearPodcastDownloadsButton_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => ClearPodcastDownloadsButton_ClickAsync(sender, e), nameof(ClearPodcastDownloadsButton_Click));

    private async Task ClearPodcastDownloadsButton_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var dialog = new ConfirmDialog(
            "Clear podcast downloads",
            "Delete all downloaded podcast episodes from disk? Your subscriptions and play history are kept.",
            "Delete");
        if (await dialog.ShowDialog<bool>(this) != true)
        {
            return;
        }

        var root = App.FolderPath;
        PodcastSpaceUsedText.Text = "Space used: clearing…";
        await Task.Run(() => PodcastSettings.ClearDownloads(root));
        LoadPodcastStorage();
    }

    private void RefreshPodcastsButton_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => RefreshPodcastsButton_ClickAsync(sender, e), nameof(RefreshPodcastsButton_Click));

    private async Task RefreshPodcastsButton_ClickAsync(object? sender, RoutedEventArgs e)
    {
        if (PodcastSubscriptionService.Instance.IsRefreshing)
        {
            return;
        }

        var original = PodcastRefreshButton.Content;
        PodcastRefreshButton.IsEnabled = false;
        PodcastRefreshButton.Content = "Refreshing…";
        try
        {
            await PodcastSubscriptionService.Instance.RefreshNowAsync(App.FolderPath);
        }
        finally
        {
            PodcastRefreshButton.Content = original;
            PodcastRefreshButton.IsEnabled = true;
            UpdatePodcastNextCheckText();
            LoadPodcastStorage();
        }
    }

    private void PopulateStats()
    {
        var music = LibraryStats.ForMusic(_allItems);
        var radio = LibraryStats.ForRadio(_allItems);

        // Library Overview
        StatMusicCount.Text = music.Songs.ToString("N0");
        StatRadioCount.Text = radio.Stations.ToString("N0");

        // Music Stats
        StatArtistCount.Text = music.Artists.ToString("N0");
        StatAlbumCount.Text = music.Albums.ToString("N0");
        StatSongCount.Text = music.Songs.ToString("N0");
        StatMusicFavorites.Text = music.Favorites.ToString("N0");
        StatTotalDuration.Text = FormatHelper.FormatDurationHuman(music.Duration);
        StatTotalFileSize.Text = FormatHelper.FormatFileSize(music.Bytes);

        // File Types (inside Music section)
        foreach (var type in music.FileTypes)
        {
            FileTypesPanel.Children.Add(CreateBreakdownRow(type.Label, $"{type.Count:N0} files", FormatHelper.FormatFileSize(type.Bytes)));
        }

        if (music.FileTypes.Count == 0)
        {
            FileTypesPanel.Children.Add(CreateStatLabel("No music files found", 0.4));
        }

        // Radio Stats
        StatRadioStations.Text = radio.Stations.ToString("N0");
        StatRadioFavorites.Text = radio.Favorites.ToString("N0");
        StatRadioCountries.Text = radio.Countries.ToString("N0");

        foreach (var genre in radio.Genres)
        {
            RadioSourcesPanel.Children.Add(CreateBreakdownRow(genre.Label, $"{genre.Count:N0} stations", null));
        }

        if (radio.Genres.Count == 0)
        {
            RadioSourcesPanel.Children.Add(CreateStatLabel("No stations", 0.4));
        }

        foreach (var codec in radio.Codecs)
        {
            RadioCodecsPanel.Children.Add(CreateBreakdownRow(codec.Label, $"{codec.Count:N0} stations", null));
        }

        if (radio.Codecs.Count == 0)
        {
            RadioCodecsPanel.Children.Add(CreateStatLabel("No codec data", 0.4));
        }

        PopulatePodcastStats();
        PopulateAudiobookStats();
    }

    /// <summary>
    /// Podcast section + overview row. Subscriptions come from the cache; downloaded
    /// episode count and size need a disk walk, so those fill in off the UI thread.
    /// The whole section stays hidden for a library with no podcast footprint.
    /// </summary>
    private void PopulatePodcastStats()
    {
        var subscriptions = PodcastCache.GetSubscriptions().Count;
        StatPodcastSubs.Text = subscriptions.ToString("N0");
        StatPodcastCount.Text = subscriptions.ToString("N0");

        var visible = subscriptions > 0;
        PodcastStatsSection.IsVisible = visible;
        OverviewPodcastLabel.IsVisible = visible;
        OverviewPodcastLink.IsVisible = visible;

        var root = App.FolderPath;
        _ = Task.Run(() =>
        {
            var downloads = LibraryStats.ForPodcastDownloads(root);

            Dispatcher.UIThread.Post(() =>
            {
                StatPodcastDownloaded.Text = downloads.Episodes.ToString("N0");
                StatPodcastSpace.Text = PodcastSettings.FormatBytes(downloads.Bytes);

                // Downloads with zero subscriptions still count as a podcast footprint.
                if (downloads.Episodes > 0 && !PodcastStatsSection.IsVisible)
                {
                    PodcastStatsSection.IsVisible = true;
                    OverviewPodcastLabel.IsVisible = true;
                    OverviewPodcastLink.IsVisible = true;
                }
            });
        });
    }

    /// <summary>
    /// Audiobook section + overview row. Hidden for a library with no books.
    /// </summary>
    private void PopulateAudiobookStats()
    {
        var books = LibraryStats.ForAudiobooks(App.FolderPath, _allItems);

        var visible = books.Books > 0;
        AudiobookStatsSection.IsVisible = visible;
        OverviewAudiobookLabel.IsVisible = visible;
        OverviewAudiobookLink.IsVisible = visible;

        if (!visible)
        {
            return;
        }

        StatAudiobookCount.Text = books.Books.ToString("N0");
        StatBookCount.Text = books.Books.ToString("N0");
        StatBookAuthors.Text = books.Authors.ToString("N0");
        StatBookChapters.Text = books.Chapters.ToString("N0");
        StatBookDuration.Text = FormatHelper.FormatDurationHuman(books.Duration);
        StatBookSize.Text = FormatHelper.FormatFileSize(books.Bytes);
    }

    private void ScrollToElement(Control target)
    {
        target.BringIntoView();
    }

    private void LinkMusicCount_Click(object? sender, RoutedEventArgs e)
    {
        ScrollToElement(MusicStatsSection);
    }

    private void LinkRadioCount_Click(object? sender, RoutedEventArgs e)
    {
        ScrollToElement(RadioStatsSection);
    }

    private void LinkPodcastCount_Click(object? sender, RoutedEventArgs e)
    {
        ScrollToElement(PodcastStatsSection);
    }

    private void LinkAudiobookCount_Click(object? sender, RoutedEventArgs e)
    {
        ScrollToElement(AudiobookStatsSection);
    }

    private static Grid CreateBreakdownRow(string label, string count, string? size)
    {
        var row = new Grid
        {
            ColumnDefinitions = size != null
                ? ColumnDefinitions.Parse("140,120,*")
                : ColumnDefinitions.Parse("200,*"),
        };

        row.Children.Add(CreateStatCell(label, 0, 0.6));
        row.Children.Add(CreateStatCell(count, 1, 1.0));

        if (size != null)
        {
            row.Children.Add(CreateStatCell(size, 2, 0.5));
        }

        return row;
    }

    private static TextBlock CreateStatCell(string text, int column, double opacity)
    {
        var tb = new TextBlock
        {
            Text = text,
            Opacity = opacity,
            // A fixed grid column doesn't clip - an over-long label (a raw codec MIME
            // type, a mile-long genre) would render straight into the next column.
            TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
        };

        if (column == 0)
        {
            ToolTip.SetTip(tb, text);
        }

        Grid.SetColumn(tb, column);
        return tb;
    }

    private static TextBlock CreateStatLabel(string text, double opacity)
    {
        return new TextBlock
        {
            Text = text,
            Opacity = opacity,
        };
    }


    private void SaveSettings()
    {
        // General
        if (_pendingFolderPath != App.FolderPath)
        {
            Preferences.SetLibraryFolder(_pendingFolderPath);
            FolderChanged = true;
        }

        new Preferences
        {
            MinimizeToTray = MinimizeToTrayCheck.IsChecked == true,
            RememberLastTrack = RememberLastTrackCheck.IsChecked == true,

            BadFormatShowInSidebar = BadFormatShowCheck.IsChecked == true,
            BadFormatNoTitle = BadFormatNoTitleCheck.IsChecked == true,
            BadFormatNoArtist = BadFormatNoArtistCheck.IsChecked == true,
            BadFormatNoYear = BadFormatNoYearCheck.IsChecked == true,
            BadFormatNoAlbumArt = BadFormatNoAlbumArtCheck.IsChecked == true,
            BadFormatLossyFormats = BadFormatLossyCheck.IsChecked == true,

            // Playback
            StreamingBufferSize = Preferences.ValueAt(Preferences.BufferSizes, BufferSizeCombo.SelectedIndex, "Medium"),
            ShuffleBy = ShuffleAlbumRadio.IsChecked == true ? ShuffleBy.Album : ShuffleBy.Song,
            AutoAdvance = AutoAdvanceCheck.IsChecked == true,
            NormalizeVolume = NormalizeVolumeCheck.IsChecked == true,
            MiniPlayerMode = MiniPlayerModeSideBySide.IsChecked == true ? MiniPlayerMode.SideBySide : MiniPlayerMode.Replace,

            // Burning
            BurnAudioGapSeconds = (double)(BurnAudioGapInput.Value ?? 2),
            BurnCdText = BurnCdTextCheck.IsChecked == true,
            BurnDataFormat = TagOf(BurnDataFormatCombo) ?? "original",
            BurnLossyQualityKbps = int.TryParse(TagOf(BurnLossyQualityCombo), out var burnKbps) ? burnKbps : 256,

            // Services
            SharingEnabled = ShareEnabledCheck.IsChecked == true,
            SharingName = Preferences.ShareNameFrom(ShareNameInput.Text),
            KeepAliveIPodSync = ServiceKeepSyncCheck.IsChecked == true,
            KeepAliveSharing = ServiceKeepSharingCheck.IsChecked == true,

            // Podcasts
            PodcastCheckInterval = TagOf(PodcastCheckIntervalCombo) ?? "day",
            PodcastNewEpisodeAction = TagOf(PodcastNewEpisodeActionCombo) ?? "recent",
            PodcastKeep = TagOf(PodcastKeepCombo) ?? "all",
        }.Save();
    }

    /// <summary>The stored value of the entry a list shows, which the entry carries as its tag.</summary>
    private static string? TagOf(ComboBox list) => (list.SelectedItem as ComboBoxItem)?.Tag?.ToString();

    // ── Services tab: library sharing ────────────────────────

    /// <summary>
    /// Shows made-up locations in place of the real ones. A picture for the manual must not
    /// carry the folders of the computer it was made on.
    /// </summary>
    internal void ShowLocationsForScreenshots(string musicFolder, string dataFolder)
    {
        FolderPathText.Text = musicFolder;
        BurnImageFolderText.Text = Path.Combine(musicFolder, ".disc-images");
        PodcastDownloadPathText.Text = Path.Combine(musicFolder, ".podcasts");
        DatabasePathText.Text = Path.Combine(dataFolder, "library.db");
        SettingsPathText.Text = Path.Combine(dataFolder, "settings.json");
    }

    /// <summary>Selects a tab by header. Used by the docs screenshot harness.</summary>
    internal void SelectTabForScreenshots(string header)
    {
        for (var i = 0; i < SettingsTabs.Items.Count; i++)
        {
            if (SettingsTabs.Items[i] is TabItem tab && (tab.Header as string) == header)
            {
                SettingsTabs.SelectedIndex = i;
                return;
            }
        }
    }

    private async Task RefreshShareStatusAsync()
    {
        var share = await _services.ReadShareAsync();

        ShareStatusText.Text = share.Status;
        ShareEnabledCheck.IsChecked = share.IsSharing;

        // Everything on this tab needs the background service, not just the share tick. The
        // keep-alive boxes hand work TO that service, and the share name is the name it would
        // advertise - with nothing answering, all of it is a control that silently does nothing.
        ShareEnabledCheck.IsEnabled = share.ServiceAvailable;
        ShareNameInput.IsEnabled = share.ServiceAvailable;
        ServiceKeepSyncCheck.IsEnabled = share.ServiceAvailable;
        ServiceKeepSharingCheck.IsEnabled = share.ServiceAvailable;
    }

    private void ShareEnabled_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => ShareEnabled_ClickAsync(sender, e), nameof(ShareEnabled_Click));

    private async Task ShareEnabled_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var wantOn = ShareEnabledCheck.IsChecked == true;
        ShareStatusText.Text = wantOn ? "Starting…" : "Stopping…";

        await _services.SetSharingAsync(wantOn, ShareNameInput.Text);

        await RefreshShareStatusAsync();
    }

    // ── Services tab ─────────────────────────────────────────

    private async Task RefreshServiceStatusAsync()
    {
        ServiceStatusText.Text = "Checking…";
        SetServiceButtons(new ServicesTabModel.ServiceButtons(false, false, false, false));

        var service = await _services.ReadServiceAsync();

        ServiceStatusText.Text = service.Status;

        if (service.CardVisible is { } cardVisible)
        {
            ServiceLifecycleCard.IsVisible = cardVisible;
        }

        SetServiceButtons(service.Buttons);

        // The share card reads the same service this method just changed, so it is re-read here
        // rather than only on open - otherwise the checkbox keeps the state it had at construction.
        await RefreshShareStatusAsync();
    }

    private void SetServiceButtons(ServicesTabModel.ServiceButtons buttons)
    {
        ServiceInstallButton.IsEnabled = buttons.Install;
        ServiceStartButton.IsEnabled = buttons.Start;
        ServiceStopButton.IsEnabled = buttons.Stop;
        ServiceUninstallButton.IsEnabled = buttons.Uninstall;
    }

    private void ServiceRefresh_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => ServiceRefresh_ClickAsync(sender, e), nameof(ServiceRefresh_Click));

    private async Task ServiceRefresh_ClickAsync(object? sender, RoutedEventArgs e)
    {
        await RefreshServiceStatusAsync();
    }

    /// <summary>Runs one privileged service action, then re-reads the real state either way.</summary>
    private async Task RunServiceActionAsync(string progress, string failurePrefix, Func<Task<DeviceHelperInstaller.InstallResult>> action)
    {
        ServiceStatusText.Text = progress;
        SetServiceButtons(new ServicesTabModel.ServiceButtons(false, false, false, false));

        var result = await action();
        if (!result.Ok)
        {
            // Show why, then still re-read: a cancelled UAC prompt leaves the previous
            // state intact and the buttons must come back.
            ServiceStatusText.Text = $"{failurePrefix}: {result.Detail}";
            SetServiceButtons(await _services.ReadButtonsAsync());
            return;
        }

        await RefreshServiceStatusAsync();
    }

    private void ServiceInstall_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => ServiceInstall_ClickAsync(sender, e), nameof(ServiceInstall_Click));

    private async Task ServiceInstall_ClickAsync(object? sender, RoutedEventArgs e)
        => await RunServiceActionAsync("Installing…", "Install failed", _services.InstallAsync);

    private void ServiceUninstall_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => ServiceUninstall_ClickAsync(sender, e), nameof(ServiceUninstall_Click));

    private async Task ServiceUninstall_ClickAsync(object? sender, RoutedEventArgs e)
        => await RunServiceActionAsync("Uninstalling…", "Uninstall failed", _services.UninstallAsync);

    private void ServiceStart_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => ServiceStart_ClickAsync(sender, e), nameof(ServiceStart_Click));

    private async Task ServiceStart_ClickAsync(object? sender, RoutedEventArgs e)
        => await RunServiceActionAsync("Starting…", "Start failed", _services.StartAsync);

    private void ServiceStop_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => ServiceStop_ClickAsync(sender, e), nameof(ServiceStop_Click));

    private async Task ServiceStop_ClickAsync(object? sender, RoutedEventArgs e)
        => await RunServiceActionAsync("Stopping…", "Stop failed", _services.StopAsync);

    private void ChangeFolderButton_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => ChangeFolderButton_ClickAsync(sender, e), nameof(ChangeFolderButton_Click));

    private async Task ChangeFolderButton_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = "Select OrgZ Music Folder",
                AllowMultiple = false
            });

        if (folders.Count > 0)
        {
            _pendingFolderPath = folders[0].Path.LocalPath;
            FolderPathText.Text = _pendingFolderPath;
        }
    }

    private void ResetFolderButton_Click(object? sender, RoutedEventArgs e)
    {
        _pendingFolderPath = string.Empty;
        FolderPathText.Text = "(No folder selected)";
    }

    private bool _resetWindowSizesPending;

    private void ResetWindowSizesButton_Click(object? sender, RoutedEventArgs e)
    {
        // Deferred to OK so both Maintenance buttons share commit semantics - Cancel
        // used to undo one but not the other.
        _resetWindowSizesPending = true;
        ResetWindowSizesButton.IsEnabled = false;
        ResetWindowSizesButton.Content = "Will reset on OK";
    }

    private void ResetSettingsButton_Click(object? sender, RoutedEventArgs e)
    {
        SettingsReset = true;
        ResetSettingsButton.IsEnabled = false;
        ResetSettingsButton.Content = "Will reset on OK";
    }

    private void OkButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_resetWindowSizesPending)
        {
            WindowSizeTracker.ResetAll();
        }

        if (SettingsReset)
        {
            Preferences.Reset();
        }
        else
        {
            SaveSettings();
        }

        Close(true);
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        FolderChanged = false;
        SettingsReset = false;
        Close(false);
    }
}
