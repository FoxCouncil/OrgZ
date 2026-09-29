// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Interactivity;
using OrgZ.Models;

namespace OrgZ.Views;

/// <summary>
/// Per-iPod sync configuration: what this device syncs (podcasts / audiobooks / favorites / which
/// playlists). Unsupported components are hidden per the device's tier claims, so a Shuffle never
/// offers audiobooks. Returns the edited <see cref="SyncPlan"/> on Save &amp; Sync, null on Cancel.
/// </summary>
public partial class SyncSettingsDialog : Window
{
    private readonly List<(int Id, CheckBox Box)> _playlistBoxes = [];

    /// <summary>The rate picked when the conversion is first switched on - iTunes' own default.</summary>
    internal const int DefaultAacBitRate = 256;

    /// <summary>"Music means all of it." Held here rather than read off the checkbox, because the
    /// checkbox also shows a third state that no click of the user's ever sets.</summary>
    private bool _allMusic;

    /// <summary>"Playlists means all of them." Same reasoning as <see cref="_allMusic"/>.</summary>
    private bool _allPlaylists;

    /// <summary>
    /// How a parent tick reads: on when it covers everything beneath it, off when it covers
    /// nothing, and the third state when some of what is beneath it is chosen and some is not.
    /// </summary>
    internal static bool? ParentState(bool coversAll, bool anySelectedBeneath)
        => coversAll ? true : anySelectedBeneath ? null : false;

    public SyncSettingsDialog() : this("Device", true, true, true, true, [], new SyncPlan()) { }

    /// <param name="supportsPlaylists">Whether the device has playlists. One that doesn't (a Shuffle) isn't offered them.</param>
    public SyncSettingsDialog(
        string deviceName,
        bool supportsPodcasts,
        bool supportsAudiobooks,
        bool supportsPlaylists,
        bool supportsTrackAdd,
        IReadOnlyList<(int Id, string Name)> playlists,
        SyncPlan current)
    {
        InitializeComponent();

        HeaderText.Text = $"Sync “{deviceName}”";

        // Auto-sync (mirror) vs manually manage (add-only). False = the safe add-only default.
        AutomaticCheck.IsChecked = current.Automatic;

        // Music is the master: ticked it means all of the music - every song, every playlist,
        // Favorites - and what sits beneath it is hidden, because there is nothing left to
        // choose. Untick it and those choices appear. A click is always all-or-nothing; the
        // third state only ever comes from what is ticked underneath.
        _allMusic = current.EntireLibrary;
        EntireLibraryCheck.IsThreeState = true;
        EntireLibraryCheck.Click += (_, _) =>
        {
            _allMusic = !_allMusic;
            RefreshHierarchy();
        };

        // Only offer what the tier actually writes - a component the device can't carry never shows.
        PodcastsCheck.IsVisible = supportsPodcasts;
        PodcastsCheck.IsChecked = current.Podcasts;

        AudiobooksCheck.IsVisible = supportsAudiobooks;
        AudiobooksCheck.IsChecked = current.Audiobooks;

        var playlistsAllowed = supportsPlaylists;
        FavoritesCheck.IsVisible = supportsPlaylists || supportsTrackAdd;
        FavoritesCheck.IsChecked = current.Favorites;

        PlaylistsHeader.IsVisible = playlistsAllowed;
        AllPlaylistsCheck.IsVisible = playlistsAllowed;
        _allPlaylists = current.AllPlaylists;
        AllPlaylistsCheck.IsThreeState = true;
        AllPlaylistsCheck.Click += (_, _) =>
        {
            _allPlaylists = !_allPlaylists;
            RefreshHierarchy();
        };

        if (playlistsAllowed)
        {
            if (playlists.Count == 0)
            {
                NoPlaylistsText.IsVisible = true;
            }
            foreach (var (id, name) in playlists)
            {
                var box = new CheckBox { Content = name, IsChecked = current.PlaylistIds.Contains(id) };
                box.Click += (_, _) => RefreshHierarchy();
                _playlistBoxes.Add((id, box));
                PlaylistList.Children.Add(box);
            }
        }

        FavoritesCheck.Click += (_, _) => RefreshHierarchy();

        // Space over fidelity: convert on the way over so an iPod holds several times as much music.
        foreach (var rate in SyncPlan.AacBitRates)
        {
            AacBitRateBox.Items.Add($"{rate} kbps");
        }
        AacBitRateBox.SelectedIndex = Math.Max(0, Array.IndexOf(SyncPlan.AacBitRates, current.ConvertToAacKbps ?? DefaultAacBitRate));
        ConvertAacCheck.IsChecked = current.ConvertToAacKbps is not null;
        ConvertAacCheck.Click += (_, _) => RefreshHierarchy();

        RefreshHierarchy();
    }

    /// <summary>
    /// Puts every tick and every nested block into the state the current choices imply: a level
    /// that covers everything beneath it hides that detail, because there is nothing left to
    /// choose there; a level that covers some of it shows the third state and stays open.
    /// </summary>
    private void RefreshHierarchy()
    {
        bool anyPlaylistPicked = _playlistBoxes.Any(p => p.Box.IsChecked == true);
        AllPlaylistsCheck.IsChecked = ParentState(_allPlaylists, anyPlaylistPicked);
        PlaylistList.IsVisible = !_allPlaylists && _playlistBoxes.Count > 0;

        bool anyMusicPicked = FavoritesCheck.IsChecked == true || _allPlaylists || anyPlaylistPicked;
        EntireLibraryCheck.IsChecked = ParentState(_allMusic, anyMusicPicked);
        MusicDetail.IsVisible = !_allMusic;

        AacBitRateBox.IsEnabled = ConvertAacCheck.IsChecked == true;
    }

    private void SyncButton_Click(object? sender, RoutedEventArgs e)
    {
        var plan = new SyncPlan
        {
            Automatic = AutomaticCheck.IsChecked == true,
            EntireLibrary = _allMusic,
            Podcasts = PodcastsCheck.IsVisible && PodcastsCheck.IsChecked == true,
            Audiobooks = AudiobooksCheck.IsVisible && AudiobooksCheck.IsChecked == true,
            Favorites = FavoritesCheck.IsVisible && FavoritesCheck.IsChecked == true,
            AllPlaylists = AllPlaylistsCheck.IsVisible && _allPlaylists,
            PlaylistIds = _playlistBoxes.Where(p => p.Box.IsChecked == true).Select(p => p.Id).ToList(),
            ConvertToAacKbps = ConvertAacCheck.IsChecked == true ? SyncPlan.AacBitRates[Math.Max(0, AacBitRateBox.SelectedIndex)] : null,
        };
        Close(plan);
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}
