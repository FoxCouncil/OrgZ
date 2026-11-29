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

/// <summary>The play queue: shuffle and repeat, play a view or a playlist, what plays next, and the way back to the playing song.</summary>
internal partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private PlaybackContext? _playbackContext;

    // ViewConfigKey of the sidebar view a playback context was started from.
    // NavigateToPlaying prefers it over the kind-based fallback, so "go to
    // current song" returns to the playlist (or Favorites, device, CD view)
    // the song is actually playing from - not just the Music tab.
    private string? _playbackOriginViewKey;

    // -- Shuffle / Repeat --

    [ObservableProperty]
    private ShuffleMode _shuffleMode = Settings.Get("OrgZ.ShuffleMode", ShuffleMode.Off);

    [ObservableProperty]
    private RepeatMode _repeatMode = Settings.Get("OrgZ.RepeatMode", RepeatMode.Off);

    [ObservableProperty]
    private double _shuffleOpacity = 0.4;

    [ObservableProperty]
    private string _repeatIcon = "fa-solid fa-repeat";

    [ObservableProperty]
    private double _repeatOpacity = 0.4;

    // -- Queue --

    [ObservableProperty]
    private bool _isQueueVisible;

    public ObservableCollection<MediaItem>? PlaybackContextUpcoming => _playbackContext?.UpcomingItems;

    /// <summary>
    /// Shuffle-by preference (Settings > Playback). Read fresh each use so an OK'd
    /// settings dialog applies without a restart.
    /// </summary>
    private static ShuffleBy ShuffleByPreference => Settings.Get("OrgZ.ShuffleBy", ShuffleBy.Song);

    partial void OnShuffleModeChanged(ShuffleMode value)
    {
        ShuffleOpacity = value == ShuffleMode.On ? 1.0 : 0.4;
        _playbackContext?.SetShuffle(value == ShuffleMode.On, ShuffleByPreference);
        Settings.Set("OrgZ.ShuffleMode", value);
        Settings.Save();
        UpdateNavigationButtons();
    }

    partial void OnRepeatModeChanged(RepeatMode value)
    {
        RepeatIcon = value == RepeatMode.One ? "fa-solid fa-arrow-rotate-left" : "fa-solid fa-repeat";
        RepeatOpacity = value == RepeatMode.Off ? 0.4 : 1.0;

        if (_playbackContext != null)
        {
            _playbackContext.RepeatMode = value;
        }

        Settings.Set("OrgZ.RepeatMode", value);
        Settings.Save();
        UpdateNavigationButtons();
    }

    [RelayCommand]
    private void ToggleShuffle()
    {
        ShuffleMode = ShuffleMode == ShuffleMode.Off ? ShuffleMode.On : ShuffleMode.Off;
    }

    /// <summary>
    /// Plays what is on screen from the top, in its own order - the playlist header's Play button.
    /// Turns shuffle OFF, so the order you can see is the order you get.
    /// </summary>
    [RelayCommand]
    private void PlayCurrentViewInOrder()
    {
        var tracks = FilteredItems.Where(i => i.Kind != MediaKind.Radio).ToList();
        if (tracks.Count == 0)
        {
            return;
        }

        ShuffleMode = ShuffleMode.Off;
        StartPlaylistPlayback(tracks, tracks[0], shuffle: false);
    }

    /// <summary>
    /// Plays a playlist from the sidebar without having to open it first - the right-click Play.
    /// The view the queue belongs to is that playlist, so "go to current song" lands there.
    /// </summary>
    internal void PlayPlaylist(SidebarItem? item)
    {
        if (item is null)
        {
            return;
        }

        var tracks = item.PlaylistId is int id ? GetPlaylistMediaItems(id)
            : item.IsFavorites ? FavoriteMusicFiles()
            : [];
        if (tracks.Count == 0)
        {
            UpdateMainStatus($"“{item.Name}” is empty.");
            return;
        }

        ShuffleMode = ShuffleMode.Off;
        StartPlaylistPlayback(tracks, tracks[0], shuffle: false, originViewKey: item.ViewConfigKey);
    }

    /// <summary>Builds a fresh queue over <paramref name="tracks"/> and starts it at
    /// <paramref name="start"/>. The one place the header's Play and Shuffle buttons differ is
    /// which song they start on and whether the queue is shuffled.</summary>
    private void StartPlaylistPlayback(List<MediaItem> tracks, MediaItem start, bool shuffle, string? originViewKey = null)
    {
        EnsurePlaybackReady();
        _playbackOriginViewKey = originViewKey ?? SelectedSidebarItem?.ViewConfigKey;
        _playbackContext?.Release();
        _playbackContext = new PlaybackContext(tracks, start, shuffle, ShuffleByPreference) { RepeatMode = RepeatMode };
        OnPropertyChanged(nameof(PlaybackContextUpcoming));
        ExecutePlayMusic(start);
    }

    /// <summary>
    /// Plays what is on screen in a random order, starting from a random song - the playlist
    /// header's Shuffle button. It turns shuffle ON rather than shuffling once, so skipping
    /// forward keeps picking at random, and the button reads the same as the transport's toggle.
    /// </summary>
    [RelayCommand]
    private void ShufflePlayCurrentView()
    {
        var tracks = FilteredItems.Where(i => i.Kind != MediaKind.Radio).ToList();
        if (tracks.Count == 0)
        {
            return;
        }

        ShuffleMode = ShuffleMode.On;
        StartPlaylistPlayback(tracks, tracks[Random.Shared.Next(tracks.Count)], shuffle: true);
    }

    [RelayCommand]
    private void CycleRepeatMode()
    {
        RepeatMode = RepeatMode switch
        {
            RepeatMode.Off => RepeatMode.All,
            RepeatMode.All => RepeatMode.One,
            RepeatMode.One => RepeatMode.Off,
            _ => RepeatMode.Off
        };
    }

    [RelayCommand]
    private void ToggleQueue()
    {
        IsQueueVisible = !IsQueueVisible;
    }

    [RelayCommand]
    /// <summary>Queues a selection to play next, preserving its order (inserted in
    /// reverse so the first selected track plays first).</summary>
    internal void PlayNext(IReadOnlyList<MediaItem> items)
    {
        for (int i = items.Count - 1; i >= 0; i--)
        {
            PlayNext(items[i]);
        }
    }

    /// <summary>Appends a selection to the queue in order.</summary>
    /// <summary>
    /// Builds a playback context without starting playback, so the queue panel has something
    /// to show. Docs screenshot harness only - a real queue comes from playing something.
    /// </summary>
    internal void SeedQueueForScreenshots(List<MediaItem> source, MediaItem start)
    {
        _playbackContext = new PlaybackContext(source, start) { RepeatMode = RepeatMode };
        OnPropertyChanged(nameof(PlaybackContextUpcoming));
    }

    internal void AddToQueue(IReadOnlyList<MediaItem> items)
    {
        foreach (var item in items)
        {
            AddToQueue(item);
        }
    }

    internal void PlayNext(MediaItem? item)
    {
        if (item == null)
        {
            return;
        }

        if (_playbackContext == null)
        {
            PlayItem(item);
            return;
        }

        _playbackContext.InsertNext(item);
        OnPropertyChanged(nameof(PlaybackContextUpcoming));
    }

    internal void AddToQueue(MediaItem? item)
    {
        if (item == null)
        {
            return;
        }

        if (_playbackContext == null)
        {
            PlayItem(item);
            return;
        }

        _playbackContext.Append(item);
        OnPropertyChanged(nameof(PlaybackContextUpcoming));
    }

    internal void RemoveFromQueue(int index)
    {
        _playbackContext?.RemoveFromUpcoming(index);
        OnPropertyChanged(nameof(PlaybackContextUpcoming));
    }

    internal void MoveInQueue(int fromIndex, int toIndex)
    {
        if (_playbackContext == null || fromIndex == toIndex)
        {
            return;
        }

        _playbackContext.MoveInUpcoming(fromIndex, toIndex);
        OnPropertyChanged(nameof(PlaybackContextUpcoming));
    }

    [RelayCommand]
    internal void ClearQueue()
    {
        _playbackContext?.ClearUpcoming();
        OnPropertyChanged(nameof(PlaybackContextUpcoming));
    }

    internal void NavigateToPlaying()
    {
        var item = CurrentPlayingItem;
        if (item == null)
        {
            return;
        }

        var target = ResolveNavigationTarget(_playbackOriginViewKey, item, LibraryItems, FlattenedPlaylistItems().ToList(), DeviceItems);
        if (target == null)
        {
            return;
        }

        // Don't clear SearchText - the per-view swap in OnSelectedSidebarItemChanged
        // restores whatever search was active in the target view (possibly nothing).
        SelectedSidebarItem = target;
        SelectedItem = item;
        ScrollToSelectedRequested?.Invoke();
    }

    /// <summary>
    /// Pure target resolution for "go to current song". The view playback started
    /// from (playlist, Favorites, device, CD) wins - the song in its context, like
    /// iTunes - and the kind-based homes are fallbacks for when that view is gone
    /// (deleted playlist, ejected device). Static so tests drive it directly.
    /// </summary>
    internal static SidebarItem? ResolveNavigationTarget(
        string? originViewKey,
        MediaItem item,
        IReadOnlyList<SidebarItem> libraryItems,
        IReadOnlyList<SidebarItem> playlistItems,
        IReadOnlyList<SidebarItem> deviceItems)
    {
        if (!string.IsNullOrEmpty(originViewKey))
        {
            var origin = libraryItems.FirstOrDefault(i => i.ViewConfigKey == originViewKey)
                ?? playlistItems.FirstOrDefault(i => i.ViewConfigKey == originViewKey)
                ?? deviceItems.FirstOrDefault(i => i.ViewConfigKey == originViewKey);
            if (origin != null)
            {
                return origin;
            }
        }

        if (item.Source?.StartsWith("device:") == true)
        {
            var viewKey = $"Device:{item.Source["device:".Length..]}";
            return deviceItems.FirstOrDefault(i => i.ViewConfigKey == viewKey);
        }

        if (item.Source == "cdda")
        {
            return deviceItems.FirstOrDefault(i => i.ViewConfigKey == "CdAudio");
        }

        return item.Kind switch
        {
            MediaKind.Music => libraryItems.FirstOrDefault(i => i.Kind == MediaKind.Music),
            MediaKind.Radio => libraryItems.FirstOrDefault(i => i.Kind == MediaKind.Radio),
            _ => null,
        };
    }
}
