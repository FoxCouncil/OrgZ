// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LibVLCSharp.Shared;

namespace OrgZ.Views;

public partial class MediaInfoDialog : Window
{
    private MediaItem _item;
    private readonly List<MediaItem> _items;
    private int _currentIndex;

    public bool ItemChanged { get; private set; }

    public MediaInfoDialog() : this(null!, []) { }

    public MediaInfoDialog(MediaItem item, List<MediaItem> items)
    {
        InitializeComponent();

        WindowSizeTracker.Track(this, "MediaInfo");

        _items = items;
        _currentIndex = items.IndexOf(item);
        if (_currentIndex < 0)
        {
            _currentIndex = 0;
        }

        _item = item;

        PopulateEqPresets();
        LoadItem(item);
        UpdateNavigationButtons();
    }

    private void LoadItem(MediaItem item)
    {
        _item = item;
        _pendingArt = null;

        Title = item.Title ?? item.FileName ?? "Media Info";

        // Audiobooks share the music panels: the tag writer accepts them
        // (AudioFileAnalyzer.WriteTagsAndReanalyze) and a blank Info tab helped no one.
        var isMusic = item.Kind is MediaKind.Music or MediaKind.Audiobook;
        var isRadio = item.Kind == MediaKind.Radio;
        var isPodcast = item.Kind == MediaKind.Podcast;

        // Tab + panel visibility. The Info tab hosts kind-specific sub-panels;
        // exactly one is visible at a time. Radio still uses its own "Station"
        // tab because the field set is unrelated.
        MusicInfoPanel.IsVisible = isMusic;
        PodcastInfoPanel.IsVisible = isPodcast;
        RadioInfoTab.IsVisible = isRadio;
        ArtworkTab.IsVisible = isMusic;
        StartStopPanel.IsVisible = isMusic || isPodcast;

        LoadSummary(item);

        if (isMusic)
        {
            LoadMusicInfo(item);
        }
        else if (isRadio)
        {
            LoadRadioInfo(item);
        }
        else if (isPodcast)
        {
            LoadPodcastInfo(item);
        }

        LoadOptions(item);
        LoadArtwork(item);
    }

    #region Summary Tab

    private void LoadSummary(MediaItem item)
    {
        // The same test as LoadItem: an audiobook is a file with tags, and its summary is the
        // file summary. With Music alone here it fell through to the radio station layout.
        var isMusic = item.Kind is MediaKind.Music or MediaKind.Audiobook;
        var isRadio = item.Kind == MediaKind.Radio;
        var isPodcast = item.Kind == MediaKind.Podcast;

        // Title line
        var durationStr = item.Duration.HasValue
            ? $" ({FormatHelper.FormatDurationCompact(item.Duration.Value)})"
            : "";
        SummaryTitle.Text = $"{item.Title ?? item.FileName ?? "Unknown"}{durationStr}";

        if (isMusic)
        {
            SummaryArtist.Text = item.Artist ?? "";
            SummaryAlbum.Text = item.Album ?? "";
        }
        else if (isPodcast)
        {
            // For podcasts: Artist is the show name, Album mirrors it; we
            // surface them under the title so the dialog clearly says "this
            // is an episode of <show>".
            SummaryArtist.Text = item.Artist ?? "";
            SummaryAlbum.Text = "";
        }
        else
        {
            SummaryArtist.Text = item.Country ?? "";
            SummaryAlbum.Text = item.Country ?? "";
        }

        // Album art -- music reads from local file tags, radio/podcast pull
        // from a URL (FaviconUrl carries the feed/episode image for podcasts).
        if (isMusic && !string.IsNullOrEmpty(item.FilePath))
        {
            Converters.RemoteImage.SetUrl(SummaryArt, null);
            Helpers.TaskObserver.FireAndForget(ShowAlbumArtAsync(SummaryArt, item.FilePath), "Get Info summary art");
        }
        else if (isMusic && Services.Sharing.ShareDiscovery.ArtUrlFor(item) is { } shareArtUrl)
        {
            // A mounted share's track has no local file - its cover rides the share's
            // /art route, served by the peer.
            SummaryArt.Source = null;
            Converters.RemoteImage.SetUrl(SummaryArt, shareArtUrl);
        }
        else if ((isRadio || isPodcast) && !string.IsNullOrWhiteSpace(item.FaviconUrl))
        {
            SummaryArt.Source = null;
            // RemoteImage owns remote artwork everywhere else: memory + disk cache, a
            // 6-way fetch gate, SVG handling, and the browser UA. The dialog used to
            // new up its own HttpClient per open and duplicate the UA string.
            Converters.RemoteImage.SetUrl(SummaryArt, item.FaviconUrl);
        }
        else
        {
            Converters.RemoteImage.SetUrl(SummaryArt, null);
            SummaryArt.Source = null;
        }

        if (isMusic)
        {
            LoadMusicSummary(item);
        }
        else if (isPodcast)
        {
            LoadPodcastSummary(item);
        }
        else
        {
            LoadRadioSummary(item);
        }

        // Common date/usage fields
        SummaryDateModified.Text = FormatHelper.FormatDateWithRelative(isMusic ? item.LastModified : null);
        SummaryPlayCount.Text = item.PlayCount.ToString();
        SummaryLastPlayed.Text = item.LastPlayed.HasValue
            ? FormatHelper.FormatDateWithRelative(item.LastPlayed)
            : "Never";
        SummaryDateAdded.Text = FormatHelper.FormatDateWithRelative(item.DateAdded);

        // Where / Stream
        if (isMusic)
        {
            SummaryWhereLabel.Text = "Where:";
            SummaryWherePath.Text = item.FilePath ?? "—";
        }
        else if (isPodcast && !string.IsNullOrWhiteSpace(item.FilePath))
        {
            SummaryWhereLabel.Text = "Downloaded:";
            SummaryWherePath.Text = item.FilePath!;
        }
        else
        {
            SummaryWhereLabel.Text = "Stream:";
            SummaryWherePath.Text = item.StreamUrl ?? "—";
        }
    }

    private void LoadMusicSummary(MediaItem item)
    {
        SummaryMediaKind.Text = item.Kind.ToString();

        SummarySize.Text = item.FileSize.HasValue ? FormatHelper.FormatFileSize(item.FileSize.Value) : "—";
        SummaryR1C2Label.Text = "Channels:";
        SummaryR1C2Value.Text = !string.IsNullOrEmpty(item.ChannelsLabel) ? item.ChannelsLabel : "—";

        SummaryR2C0Label.Text = "Bit Depth:";
        SummaryR2C0Value.Text = item.BitDepth is > 0 ? $"{item.BitDepth}-bit" : "—";

        // Items scanned before BitDepth existed have null here - probe the file so the
        // field fills without a full rescan. Off-thread: this is a second TagLib open of
        // a possibly-sleeping disk, and it used to block the dialog's first paint.
        if (item.BitDepth is null && !string.IsNullOrEmpty(item.FilePath))
        {
            var probePath = item.FilePath;
            // An unreadable file gives no value, and the dash stays.
            _ = Task.Run(() => Services.MediaItemEdits.ReadBitDepth(probePath)).ContinueWith(t =>
            {
                if (t.Result is not int bits || !string.Equals(_item.FilePath, probePath, StringComparison.Ordinal))
                {
                    return;
                }
                item.BitDepth = bits;
                SummaryR2C0Value.Text = $"{bits}-bit";
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.FromCurrentSynchronizationContext());
        }
        SummaryR2C2Label.Text = "Genre:";
        SummaryR2C2Value.Text = !string.IsNullOrEmpty(item.Genre) ? item.Genre : "—";

        SummaryR3C0Label.Text = "Bit Rate:";
        SummaryR3C0Value.Text = item.AudioBitrate is > 0 ? $"{item.AudioBitrate} kbps" : "—";
        SummaryKind.Text = item.KindLabel;

        SummaryR4C0Label.Text = "Sample Rate:";
        SummaryR4C0Value.Text = item.SampleRate is > 0 ? $"{item.SampleRate:N0} Hz" : "—";
        SummaryR4C2Label.Text = "Codec:";
        SummaryR4C2Value.Text = !string.IsNullOrEmpty(item.CodecDescription) ? item.CodecDescription : "—";

        SummaryR5C0Label.Text = "Encoded with:";
        SummaryR5C0Value.Text = !string.IsNullOrEmpty(item.EncoderSettings) ? item.EncoderSettings : "—";
        SummaryR5C2Label.Text = "";
        SummaryR5C2Value.Text = "";
    }

    private void LoadRadioSummary(MediaItem item)
    {
        SummaryMediaKind.Text = item.Kind.ToString();

        SummarySize.Text = item.Bitrate is > 0 ? $"{item.Bitrate} kbps" : "—";
        SummaryR1C2Label.Text = "Country:";
        SummaryR1C2Value.Text = !string.IsNullOrEmpty(item.Country) ? item.Country : "—";

        SummaryR2C0Label.Text = "Codec:";
        SummaryR2C0Value.Text = item.CodecLabel;
        SummaryR2C2Label.Text = "Votes:";
        SummaryR2C2Value.Text = item.Votes is > 0 ? $"{item.Votes:N0}" : "—";

        SummaryR3C0Label.Text = "Clicks:";
        SummaryR3C0Value.Text = item.ClickCount is > 0 ? $"{item.ClickCount:N0}" : "—";
        SummaryKind.Text = "Internet Radio";

        SummaryR4C0Label.Text = "";
        SummaryR4C0Value.Text = "";
        SummaryR4C2Label.Text = "";
        SummaryR4C2Value.Text = "";
        ClearSummaryRow5();
    }

    private void ClearSummaryRow5()
    {
        SummaryR5C0Label.Text = "";
        SummaryR5C0Value.Text = "";
        SummaryR5C2Label.Text = "";
        SummaryR5C2Value.Text = "";
    }

    /// <summary>
    /// Podcast variant of the Summary tab. Fills the same grid slots the radio
    /// path uses, with podcast-appropriate labels: show name, duration, publish
    /// date. Hides codec/votes/clicks (radio-only). Type label reads "Podcast".
    /// </summary>
    private void LoadPodcastSummary(MediaItem item)
    {
        SummaryMediaKind.Text = item.Kind.ToString();

        // Row 1: Size (file size when downloaded, otherwise blank) + Show
        SummarySize.Text = item.FileSize.HasValue
            ? FormatHelper.FormatFileSize(item.FileSize.Value)
            : "—";

        SummaryR1C2Label.Text = "Show:";
        SummaryR1C2Value.Text = !string.IsNullOrEmpty(item.Artist) ? item.Artist : "—";

        // Row 2: Duration + Published
        SummaryR2C0Label.Text = "Duration:";
        SummaryR2C0Value.Text = item.Duration.HasValue
            ? FormatHelper.FormatDurationCompact(item.Duration.Value)
            : "—";

        SummaryR2C2Label.Text = "Published:";
        SummaryR2C2Value.Text = FormatHelper.FormatDateWithRelative(item.DateAdded);

        // Row 3: leave first slot blank, Type column populated by shared row
        SummaryR3C0Label.Text = "";
        SummaryR3C0Value.Text = "";
        SummaryKind.Text = "Podcast";

        // Row 4 reserved for Podcast 2.0 augmentations (chapters URL, transcript
        // URL, persons) once the DTO carries them; blank for now.
        SummaryR4C0Label.Text = "";
        SummaryR4C0Value.Text = "";
        SummaryR4C2Label.Text = "";
        SummaryR4C2Value.Text = "";
        ClearSummaryRow5();
    }

    #endregion

    #region Info Tab

    private void LoadMusicInfo(MediaItem item)
    {
        InfoName.Text = item.Title ?? "";
        InfoArtist.Text = item.Artist ?? "";
        InfoYear.Text = item.Year is > 0 ? item.Year.ToString() : "";
        InfoComposer.Text = item.Composer ?? "";
        InfoTrack.Text = item.Track is > 0 ? item.Track.ToString() : "";
        InfoTotalTracks.Text = item.TotalTracks is > 0 ? item.TotalTracks.ToString() : "";
        InfoAlbum.Text = item.Album ?? "";
        InfoDisc.Text = item.Disc is > 0 ? item.Disc.ToString() : "";
        InfoTotalDiscs.Text = item.TotalDiscs is > 0 ? item.TotalDiscs.ToString() : "";
        InfoComments.Text = item.Comment ?? "";
        InfoGenre.Text = item.Genre ?? "";
        InfoBPM.Text = item.Bpm is > 0 ? item.Bpm.ToString() : "";
    }

    private void LoadRadioInfo(MediaItem item)
    {
        // A user's own station is fully editable; a bundled station's catalogue fields
        // reload from the shipped JSON every launch (they'd overwrite any edit), so only
        // the name persists for those - via the RadioState overlay.
        var editable = item.Source == "user";
        RadioInfoTags.IsReadOnly = !editable;
        RadioInfoStreamUrl.IsReadOnly = !editable;
        RadioInfoHomepage.IsReadOnly = !editable;

        RadioInfoName.Text = item.Title ?? "";
        RadioInfoTags.Text = item.Tags ?? "";
        RadioInfoStreamUrl.Text = item.StreamUrl ?? "";
        RadioInfoSource.Text = string.IsNullOrWhiteSpace(item.Tags) ? "—" : item.Tags;
        RadioInfoCountry.Text = item.Country ?? "";
        RadioInfoHomepage.Text = item.HomepageUrl ?? "";
        RadioInfoCodec.Text = item.CodecLabel;
        RadioInfoBitrate.Text = item.Bitrate is > 0 ? $"{item.Bitrate} kbps" : "—";
    }

    private void LoadPodcastInfo(MediaItem item)
    {
        PodcastInfoTitle.Text = item.Title ?? "";
        PodcastInfoShow.Text = item.Artist ?? "";
        PodcastInfoDuration.Text = item.Duration.HasValue
            ? FormatHelper.FormatDurationCompact(item.Duration.Value)
            : "—";
        PodcastInfoPublished.Text = FormatHelper.FormatDateWithRelative(item.DateAdded);

        // Show notes ride on the Comment field -- the canonical "long
        // description" slot on MediaItem. PodcastIndex ships basic HTML;
        // HtmlInlinesBuilder turns it into a flow of Runs + LineBreaks where
        // anchor tags + bare URLs become hyperlink-styled runs that the
        // PointerPressed handler below opens with the OS shell.
        PodcastInfoNotes.Inlines?.Clear();

        if (PodcastInfoNotes.Inlines is { } inlines)
        {
            foreach (var inline in HtmlInlinesBuilder.Build(item.Comment))
            {
                inlines.Add(inline);
            }
        }

        PodcastInfoStreamUrl.Text = item.StreamUrl ?? "";
        PodcastInfoHomepage.Text = item.HomepageUrl ?? "";
    }

    private void PodcastInfoNotes_PointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (e.Source is not Avalonia.Controls.Documents.Run run)
        {
            return;
        }

        var url = HtmlInlinesBuilder.GetUrl(run);

        if (string.IsNullOrEmpty(url))
        {
            return;
        }

        if (!e.GetCurrentPoint(PodcastInfoNotes).Properties.IsLeftButtonPressed)
        {
            return;
        }

        WebLink.Open(url);
        e.Handled = true;
    }

    #endregion

    #region Options Tab

    private void PopulateEqPresets()
    {
        EqPresetCombo.Items.Add(new ComboBoxItem { Content = "None" });

        try
        {
            using var eq = new Equalizer();
            var count = eq.PresetCount;
            for (uint i = 0; i < count; i++)
            {
                EqPresetCombo.Items.Add(new ComboBoxItem { Content = eq.PresetName(i) });
            }
        }
        catch
        {
            // LibVLC not available at design time
        }

        EqPresetCombo.SelectedIndex = 0;
    }

    private void LoadOptions(MediaItem item)
    {
        VolumeAdjustmentSlider.Value = item.VolumeAdjustment;

        // Find EQ preset in combo
        EqPresetCombo.SelectedIndex = 0;
        if (!string.IsNullOrEmpty(item.EqPreset))
        {
            for (int i = 0; i < EqPresetCombo.Items.Count; i++)
            {
                if (EqPresetCombo.Items[i] is ComboBoxItem ci && (string)ci.Content! == item.EqPreset)
                {
                    EqPresetCombo.SelectedIndex = i;
                    break;
                }
            }
        }

        RatingBox.Rating = item.Rating is > 0 ? item.Rating : null;

        UseStartTimeCheck.IsChecked = item.UseStartTime;
        UseStopTimeCheck.IsChecked = item.UseStopTime;
        StartTimeBox.Text = item.StartTime.HasValue ? FormatHelper.FormatTimeSpan(item.StartTime.Value) : "0:00";
        StopTimeBox.Text = item.StopTime.HasValue ? FormatHelper.FormatTimeSpan(item.StopTime.Value) : (item.Duration.HasValue ? FormatHelper.FormatTimeSpan(item.Duration.Value) : "0:00");
    }

    #endregion

    #region Artwork Tab

    private void LoadArtwork(MediaItem item)
    {
        // Art lives in the file: no local file, nothing to edit.
        var editable = item.Kind == MediaKind.Music && !string.IsNullOrEmpty(item.FilePath) && File.Exists(item.FilePath);
        ArtworkAddButton.IsEnabled = editable;
        ArtworkStatusText.Text = editable ? string.Empty : "This track has no local file to store artwork in.";

        if (item.Kind == MediaKind.Music && !string.IsNullOrEmpty(item.FilePath))
        {
            // Served from the same per-file cache the Summary tab filled; Delete's
            // enabled state settles with the image (see ShowAlbumArtAsync).
            ArtworkDeleteButton.IsEnabled = false;
            Helpers.TaskObserver.FireAndForget(ShowAlbumArtAsync(ArtworkImage, item.FilePath), "Get Info artwork");
        }
        else
        {
            ArtworkImage.Source = null;
            ArtworkDeleteButton.IsEnabled = false;
        }
    }

    private void ArtworkAdd_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => ArtworkAdd_ClickAsync(sender, e), nameof(ArtworkAdd_Click));

    private async Task ArtworkAdd_ClickAsync(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_item.FilePath))
        {
            return;
        }

        var picked = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "Choose Album Artwork",
            AllowMultiple = false,
            FileTypeFilter = [new Avalonia.Platform.Storage.FilePickerFileType("Images") { Patterns = ["*.jpg", "*.jpeg", "*.png"] }],
        });

        var path = picked?.Count > 0 ? picked[0].Path.LocalPath : null;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        ChooseArtwork(path);
    }

    // An artwork change waits for OK (or Previous/Next) like every other edit in this dialog,
    // so Cancel leaves the file as it was. Null: no change. Data null: remove the artwork.
    private Services.MediaItemEdits.Artwork? _pendingArt;

    /// <summary>
    /// What Add does once an image file is chosen: check the image, show it, and keep it for
    /// the save. A bad image is refused here, not at OK.
    /// </summary>
    internal void ChooseArtwork(string imagePath)
    {
        if (Services.MediaItemEdits.LoadArtwork(imagePath, out var error) is not { Data: { } data } chosen)
        {
            ArtworkStatusText.Text = error;
            return;
        }

        _pendingArt = chosen;
        ArtworkImage.Source = Helpers.ImageDecoder.Decode(data, 400);
        ArtworkDeleteButton.IsEnabled = true;
        ArtworkStatusText.Text = string.Empty;
    }

    private void ArtworkDelete_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_item.FilePath))
        {
            return;
        }

        _pendingArt = new Services.MediaItemEdits.Artwork(null, null);
        ArtworkImage.Source = null;
        ArtworkDeleteButton.IsEnabled = false;
        ArtworkStatusText.Text = string.Empty;
    }

    /// <summary>
    /// Stores the pending artwork change in the file. False when the write failed: the reason
    /// is shown on the Artwork tab and the caller keeps the dialog on this item.
    /// </summary>
    private bool ApplyPendingArtwork()
    {
        if (_pendingArt is not { } art || string.IsNullOrEmpty(_item.FilePath))
        {
            return true;
        }

        if (Services.MediaItemEdits.StoreArtwork(_item.FilePath, art) is { } error)
        {
            ArtworkStatusText.Text = error;
            ArtworkTab.IsSelected = true;
            return false;
        }

        // The file's art just changed under the per-file cache.
        _pendingArt = null;
        _artCachePath = null;
        _artCacheBitmap = null;
        ItemChanged = true;
        return true;
    }

    #endregion

    #region Save Logic

    /// <summary>False when the artwork could not be stored; nothing else is written then.</summary>
    private bool SaveCurrentItem()
    {
        // Artwork first: it is the one write that reports a failure, and the tag write
        // below reads the file again, art included.
        if (!ApplyPendingArtwork())
        {
            return false;
        }

        Services.MediaItemEdits.Store(
            _item,
            _item.Kind is MediaKind.Music or MediaKind.Audiobook ? TagsInTheBoxes() : null,
            _item.Kind == MediaKind.Radio ? StationInTheBoxes() : null,
            OptionsInTheControls());

        ItemChanged = true;
        return true;
    }

    private Services.MediaItemEdits.Tags TagsInTheBoxes() => Services.MediaItemEdits.Tags.FromText(
        InfoName.Text, InfoArtist.Text, InfoAlbum.Text, InfoYear.Text, InfoTrack.Text, InfoTotalTracks.Text, InfoDisc.Text, InfoTotalDiscs.Text,
        InfoGenre.Text, InfoComposer.Text, InfoComments.Text, InfoBPM.Text);

    private Services.MediaItemEdits.Station StationInTheBoxes()
        => new(RadioInfoName.Text, RadioInfoStreamUrl.Text, RadioInfoTags.Text, RadioInfoHomepage.Text);

    private Services.MediaItemEdits.Options OptionsInTheControls()
    {
        var eqName = (EqPresetCombo.SelectedItem as ComboBoxItem)?.Content as string;

        return new Services.MediaItemEdits.Options(
            VolumeAdjustment: (int)VolumeAdjustmentSlider.Value,
            EqPreset: eqName == "None" ? null : eqName,
            Rating: RatingBox.Rating is > 0 ? RatingBox.Rating : null,
            UseStartTime: UseStartTimeCheck.IsChecked == true,
            UseStopTime: UseStopTimeCheck.IsChecked == true,
            StartTime: FormatHelper.TryParseTimeSpan(StartTimeBox.Text),
            StopTime: FormatHelper.TryParseTimeSpan(StopTimeBox.Text));
    }

    #endregion

    #region Navigation

    private void UpdateNavigationButtons()
    {
        PreviousButton.IsEnabled = _currentIndex > 0;
        NextButton.IsEnabled = _currentIndex < _items.Count - 1;
    }

    private void NavigateTo(int index)
    {
        if (index < 0 || index >= _items.Count)
        {
            return;
        }

        // Auto-save current item before navigating (iTunes behavior)
        if (!SaveCurrentItem())
        {
            return;
        }

        _currentIndex = index;
        LoadItem(_items[_currentIndex]);
        UpdateNavigationButtons();
    }

    private void PreviousButton_Click(object? sender, RoutedEventArgs e)
    {
        NavigateTo(_currentIndex - 1);
    }

    private void NextButton_Click(object? sender, RoutedEventArgs e)
    {
        NavigateTo(_currentIndex + 1);
    }

    #endregion

    #region Dialog Buttons

    private void OkButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!SaveCurrentItem())
        {
            return;
        }

        Close(true);
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        // Nothing to put back: the item is not changed before a save.
        _pendingArt = null;
        Close(false);
    }

    #endregion

    #region Helpers

    // Embedded art, read ONCE per file and shared by the Summary and Artwork tabs.
    // Both tabs used to call the synchronous reader on the UI thread for the same file,
    // so every open and every Previous/Next paid two TagLib opens and two full-size
    // decodes - on a sleeping disk that froze the dialog outright.
    private string? _artCachePath;
    private Bitmap? _artCacheBitmap;

    private async Task<Bitmap?> AlbumArtAsync(string filePath)
    {
        if (string.Equals(_artCachePath, filePath, StringComparison.Ordinal))
        {
            return _artCacheBitmap;
        }

        var bitmap = await Task.Run(() => LoadAlbumArtBitmap(filePath));
        _artCachePath = filePath;
        _artCacheBitmap = bitmap;
        return bitmap;
    }

    /// <summary>Loads embedded art off-thread and shows it - unless the user already navigated on.</summary>
    private async Task ShowAlbumArtAsync(Image target, string filePath)
    {
        var bitmap = await AlbumArtAsync(filePath);

        // Previous/Next can land while the read is in flight; the newest item wins.
        if (string.Equals(_item.FilePath, filePath, StringComparison.Ordinal))
        {
            // An artwork change made while the read was in flight is what the tab shows.
            if (ReferenceEquals(target, ArtworkImage) && _pendingArt is not null)
            {
                return;
            }

            target.Source = bitmap;
            ArtworkDeleteButton.IsEnabled = ArtworkAddButton.IsEnabled && bitmap is not null;
        }
    }

    private static Bitmap? LoadAlbumArtBitmap(string filePath)
    {
        try
        {
            if (Services.MediaItemEdits.ReadEmbeddedArtwork(filePath) is { } picture)
            {
                // Decoded to the largest size the dialog can show rather than the source's
                // full resolution - a 3000×3000 cover became a 36 MB GPU upload to fill a
                // 200px box.
                return Helpers.ImageDecoder.Decode(picture, 400);
            }
        }
        catch { }

        return null;
    }

    #endregion
}
