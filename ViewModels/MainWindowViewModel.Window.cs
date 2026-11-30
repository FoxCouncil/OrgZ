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

/// <summary>Windows and menus: the mini-player, the dialogs, the Help menu, updates, and exit.</summary>
internal partial class MainWindowViewModel : ObservableObject, IDisposable
{
    internal ObservableCollection<string> Messages { get; } = [];

    private MiniPlayerWindow? _miniPlayer;

    /// <summary>
    /// Opens the mini-player.  In <see cref="MiniPlayerMode.Replace"/> (iTunes-style)
    /// mode, the main window is hidden; in <see cref="MiniPlayerMode.SideBySide"/>
    /// mode both windows remain visible.  Idempotent - if the mini-player is already
    /// open the call becomes a focus request.
    /// </summary>
    [RelayCommand]
    internal void ToggleMiniPlayer()
    {
        if (_miniPlayer != null)
        {
            _miniPlayer.Activate();
            return;
        }

        var mode = LoadMiniPlayerMode();

        _miniPlayer = new MiniPlayerWindow { DataContext = this };
        _miniPlayer.RestoreMainRequested += () =>
        {
            _window.Show();
            _window.Activate();
        };
        _miniPlayer.Closed += (_, _) =>
        {
            _miniPlayer = null;
            // The mini-player's X button calls Shutdown(), which closes us first.
            // Don't try to re-show the main window if its native handle is already
            // gone - Avalonia throws InvalidOperationException("Cannot re-show a
            // closed window") and the unhandled exception crashes the process.
            if (!_window.IsVisible && _window.PlatformImpl != null)
            {
                _window.Show();
                _window.Activate();
            }
        };

        _miniPlayer.Show();

        if (mode == MiniPlayerMode.Replace)
        {
            _window.Hide();
        }
    }

    internal static MiniPlayerMode LoadMiniPlayerMode()
    {
        var raw = Settings.Get("OrgZ.MiniPlayer.Mode", nameof(MiniPlayerMode.Replace));
        return Enum.TryParse<MiniPlayerMode>(raw, ignoreCase: true, out var mode)
            ? mode
            : MiniPlayerMode.Replace;
    }

    internal static void SaveMiniPlayerMode(MiniPlayerMode mode)
    {
        Settings.Set("OrgZ.MiniPlayer.Mode", mode.ToString());
        Settings.Save();
    }

    [RelayCommand]
    private void ExitApplication()
    {
        // Shutdown rather than Close: the minimize-to-tray Closing intercept only
        // swallows plain window closes, and an explicit File > Exit must actually exit.
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
            return;
        }

        _window.Close();
    }

    private const string GitHubUrl = "https://github.com/FoxCouncil/OrgZ";

    /// <summary>The manual for this build. Docs deploy versioned (mike) alongside every release, so
    /// an installed app links to its own version's pages forever - never a newer release's docs.</summary>
    internal static string ManualUrl =>
        typeof(MainWindowViewModel).Assembly.GetName().Version is { } v
            ? $"https://foxcouncil.github.io/OrgZ/{v.Major}.{v.Minor}.{v.Build}/"
            : "https://foxcouncil.github.io/OrgZ/latest/";

    // ── Updates (Help menu) ───────────────────────────────────

    private readonly UpdateService _updates = new();

    /// <summary>
    /// The Help-menu entry's text: "Check for Updates..." until a newer release is known,
    /// then "There are updates...". Nothing downloads or elevates until the user picks it.
    /// </summary>
    [ObservableProperty]
    private string _updateMenuHeader = UpdateService.CheckLabel;

    /// <summary>Quiet startup check - no download, no prompt, just the menu label.</summary>
    internal async Task RefreshUpdateStatusAsync()
    {
        var available = await _updates.CheckAsync();
        UI(() => UpdateMenuHeader = UpdateService.MenuLabel(available));
    }

    [RelayCommand]
    private async Task CheckForUpdates()
    {
        // Picking the menu IS the go-ahead, so a found update installs immediately and
        // Windows' elevation prompt serves as the "install this?" confirmation. What it
        // must never do is nothing: the first version only wrote to the status bar, which
        // on a machine that was already up to date was indistinguishable from a dead menu
        // item - reported as exactly that.
        if (_updates.PendingVersion is null)
        {
            UpdateMainStatus("Checking for updates...");
            var found = await _updates.CheckAsync();
            UpdateMenuHeader = UpdateService.MenuLabel(found);

            if (!found)
            {
                UpdateMainStatus("OrgZ is up to date.");
                await new Views.ConfirmDialog("Updates", $"OrgZ {App.Version} is up to date.", "OK", showCancel: false)
                    .ShowDialog(_window);
                return;
            }
        }

        var version = _updates.PendingVersion;
        UpdateMainStatus($"Downloading OrgZ {version}...");

        if (await _updates.ApplyAsync() is { } error)
        {
            UpdateMainStatus($"Update failed: {error}");
            await new Views.ConfirmDialog("Update failed", error, "OK", showCancel: false).ShowDialog(_window);
        }
    }

    [RelayCommand]
    private void OpenManual() => Helpers.WebLink.Open(ManualUrl);

    [RelayCommand]
    private void OpenGitHub() => Helpers.WebLink.Open(GitHubUrl);

    [RelayCommand]
    private void ReportBug() => Helpers.WebLink.Open($"{GitHubUrl}/issues/new");

    [RelayCommand]
    internal async Task ShowAbout()
    {
        var logo = new Avalonia.Controls.Image
        {
            Source = new Bitmap(AssetLoader.Open(new Uri("avares://Orgz/Assets/app-icon-1024.png"))),
            Width = 64,
            Height = 64,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var dialog = new Window
        {
            Title = "About OrgZ",
            MinWidth = 300,
            MinHeight = 260,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = true,
            Classes = { "orgzDialog" },
            Content = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    logo,
                    new TextBlock
                    {
                        Text = "OrgZ",
                        FontSize = 24,
                        FontWeight = FontWeight.Bold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 8, 0, 0)
                    },
                    new TextBlock
                    {
                        Text = $"Version {App.Version}",
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 4, 0, 0)
                    },
                    new TextBlock
                    {
                        Text = "Made Because I Love A \ud83d\udc2f!",
                        FontSize = 14,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 12, 0, 0)
                    },
                    new TextBlock
                    {
                        Text = "\u00a9 2026 FoxCouncil",
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 12, 0, 0)
                    },
                    new Button
                    {
                        Content = "github.com/FoxCouncil/OrgZ",
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 8, 0, 0),
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        Foreground = new SolidColorBrush(Color.Parse("#4A9EFF")),
                        Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
                        Padding = new Thickness(0),
                    },
                }
            }
        };

        var ghButton = (Button)((StackPanel)dialog.Content!).Children[^1];
        ghButton.Click += (_, _) => Helpers.WebLink.Open(GitHubUrl);

        await dialog.ShowDialog(_window);
    }

    internal async Task ShowMediaInfo()
    {
        if (SelectedItem == null)
        {
            return;
        }

        var dialog = new Views.MediaInfoDialog(SelectedItem, FilteredItems);
        var result = await dialog.ShowDialog<bool?>(_window);

        if (result == true && dialog.ItemChanged)
        {
            ApplyFilter();
            UpdateData();
        }
    }

    /// <summary>
    /// Shared entry point for the Get Info dialog when the caller has an
    /// arbitrary MediaItem that isn't part of the active <see cref="FilteredItems"/>
    /// list (the podcast feed-detail view, for example, drives off its own
    /// collection). Same dialog as Music / Radio "Get Info" so the action means
    /// the same thing everywhere.
    /// </summary>
    internal async Task ShowMediaInfoForItemAsync(MediaItem item)
    {
        var dialog = new Views.MediaInfoDialog(item, [item]);
        await dialog.ShowDialog<bool?>(_window);
    }

    [RelayCommand]
    internal async Task ShowSettings()
    {
        var dialog = new Views.SettingsDialog(_allItems, _serviceClient);
        // The main window can be hidden when the mini-player is up - Avalonia 12 throws
        // "Cannot show window with non-visible owner" if we use it as the dialog parent.
        // Fall back to whichever visible top-level Avalonia knows about.
        var owner = (Avalonia.Application.Current?.ApplicationLifetime
                     as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
                    ?.Windows.FirstOrDefault(w => w.IsVisible) ?? _window;
        var result = await dialog.ShowDialog<bool?>(owner);

        if (result != true)
        {
            return;
        }

        // Sidebar composition depends on settings - refresh in case one was toggled
        RebuildLibraryItems();

        // Sound Check (OrgZ.NormalizeVolume) may have just been toggled - re-apply loudness
        // normalization to the CURRENT track so the difference is audible the moment the dialog
        // closes, not only on the next track.
        SetupNormalization(CurrentPlayingItem);

        // Shuffle by Song/Album may have changed - a live shuffled queue reorders to match.
        if (ShuffleMode == ShuffleMode.On)
        {
            _playbackContext?.SetShuffle(true, ShuffleByPreference);
        }

        if (dialog.SettingsReset)
        {
            Stop();
            _window.Title = $"OrgZ v{App.Version} - [No folder selected]";
            return;
        }

        if (dialog.FolderChanged)
        {
            Stop();
            ClearPlayback();

#if WINDOWS
            _thumbBarService?.SetPlayingState(false);
#endif
            _nowPlaying?.SetPlaybackStatus("Stopped");

            _allItems.RemoveAll(i => i.Kind == MediaKind.Music);
            FilteredItems = [];

            _window.Title = App.FolderPath != string.Empty
                ? $"OrgZ v{App.Version} - {App.FolderPath}"
                : $"OrgZ v{App.Version} - [No folder selected]";

            _folderWatcher?.Stop();

            if (App.FolderPath != string.Empty)
            {
                await ScanAndAnalyzeLibraryAsync();
                StartFolderWatcher();
            }
        }

    }

    private void AddMessage(string line)
    {
        Messages.Add(line);
        while (Messages.Count > Services.MessageLogSink.Limit)
        {
            Messages.RemoveAt(0);
        }

        StatusBar.ErrorCount = Messages.Count;
    }

    internal async Task ShowMessageLog()
    {
        var dialog = new Views.MessageLogDialog(Messages, "Errors");
        await dialog.ShowDialog(_window);
        StatusBar.ErrorCount = Messages.Count;
    }
}
