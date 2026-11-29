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

/// <summary>Changes the user makes to the library: rating, the row tick, remove, import, export, and where a copied file goes.</summary>
internal partial class MainWindowViewModel
{
    /// <summary>
    /// "Import Audiobooks..." (the Audiobooks sidebar entry's context menu): picks files the user
    /// already owns and copies them into {library}/.audiobooks/{Author}/{Book}/ - where LOCATION
    /// makes them audiobooks regardless of tagging - then folds them in with a delta scan.
    /// </summary>
    internal async Task ImportAudiobooksAsync()
    {
        if (string.IsNullOrWhiteSpace(App.FolderPath))
        {
            UpdateMainStatus("Set a library folder first.");
            return;
        }

        var files = await _window.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "Import Audiobooks",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new Avalonia.Platform.Storage.FilePickerFileType("Audiobook Files") { Patterns = ["*.m4b", "*.m4a", "*.mp3", "*.aac"] },
                new Avalonia.Platform.Storage.FilePickerFileType("All Files") { Patterns = ["*"] }
            ]
        });
        if (files.Count == 0)
        {
            return;
        }

        int copied = 0, skipped = 0;
        await Task.Run(() =>
        {
            foreach (var picked in files)
            {
                var source = picked.Path.LocalPath;
                if (!FileScanner.IsSupportedExtension(source))
                {
                    skipped++;
                    continue;
                }
                try
                {
                    var dest = AudiobookDownloadService.ImportDestinationFor(App.FolderPath, source);
                    if (File.Exists(dest))
                    {
                        skipped++;   // already imported - importing twice shouldn't duplicate
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(source, dest);
                    copied++;
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Audiobook import failed for {Source}", source);
                    skipped++;
                }
            }
        });

        _log.Information("Audiobook import: {Copied} copied, {Skipped} skipped", copied, skipped);
        UpdateMainStatus(skipped == 0
            ? $"Imported {copied} audiobook file(s)."
            : $"Imported {copied} audiobook file(s), skipped {skipped}.");
        if (copied > 0)
        {
            await ScanAndAnalyzeLibraryAsync();
        }
    }

    /// <summary>
    /// The library path a share track copies to - the same layout a CD rip and an iPod
    /// sync-to-library use: {Music}/{Artist}/{Album}/{NN - Title}.ext, deduped with a
    /// " (2)" suffix. A flat name at the library root (the old behaviour) sorted nowhere.
    ///
    /// Every part of the name arrives over the wire from the share, so every part is
    /// sanitised - the extension included, which is the one component that isn't a tag -
    /// and the finished path is asserted to still be inside the library folder. A share
    /// must not be able to steer a download anywhere else the user can write.
    /// </summary>
    internal static string LibraryDestinationFor(MediaItem track)
    {
        var artist = LibrarySegment(track.Artist, "Unknown Artist");
        var album = LibrarySegment(track.Album, "Unknown Album");
        var destDir = Path.Combine(App.FolderPath, artist, album);

        var title = string.IsNullOrWhiteSpace(track.Title) ? track.Id : track.Title!;
        var baseName = LibrarySegment(track.Track is { } trackNo && trackNo > 0 ? $"{trackNo:00} - {title}" : title, "Unknown");
        var ext = Services.Sharing.ShareDiscovery.SafeExtension(track.Extension) ?? ".mp3";

        var dest = Path.Combine(destDir, baseName + ext);
        for (var n = 2; File.Exists(dest); n++)
        {
            dest = Path.Combine(destDir, $"{baseName} ({n}){ext}");
        }

        if (!IsInsideLibraryFolder(dest))
        {
            throw new InvalidOperationException($"Destination “{dest}” is outside the library folder.");
        }

        return dest;
    }

    /// <summary>
    /// One sanitised segment of the library layout, never empty and never a relative step.
    /// A remote catalogue supplies these, and a segment that can climb ("..") or vanish
    /// would move the write out of the artist/album folder it is supposed to land in.
    /// </summary>
    private static string LibrarySegment(string? value, string fallback)
    {
        var safe = SanitizeFolderName(string.IsNullOrWhiteSpace(value) ? fallback : value!);
        return safe.Length == 0 || safe is "." or ".." ? fallback : safe;
    }

    /// <summary>
    /// True when <paramref name="path"/> resolves to somewhere under the library folder.
    /// Case folding follows the platform: Linux paths are case-sensitive, Windows and macOS
    /// are not, and folding on Linux would let "/home/fox/music" pass for "/home/fox/Music".
    /// </summary>
    private static bool IsInsideLibraryFolder(string path)
    {
        try
        {
            var root = Path.GetFullPath(App.FolderPath);
            if (!root.EndsWith(Path.DirectorySeparatorChar))
            {
                root += Path.DirectorySeparatorChar;
            }

            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return Path.GetFullPath(path).StartsWith(root, comparison);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Couldn't resolve {Path} against the library folder", path);
            return false;
        }
    }

    /// <summary>
    /// File > Export Library - writes the whole local music library out as a playlist file the user
    /// names (format from the chosen extension). Was a disabled placeholder; PlaylistExporter already
    /// does the work, so it's a real feature now. Audiobooks/podcasts/device/CD tracks are excluded -
    /// this is the music library, matching the Music view.
    /// </summary>
    [RelayCommand]
    internal async Task ExportLibrary()
    {
        var tracks = _allItems
            .Where(i => i.Kind == MediaKind.Music && i.Source == null && !string.IsNullOrEmpty(i.FilePath))
            .ToList();
        if (tracks.Count == 0)
        {
            UpdateMainStatus("Your library has no music to export.");
            return;
        }

        var file = await _window.StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = "Export Library",
            SuggestedFileName = "OrgZ Library.m3u8",
            FileTypeChoices =
            [
                new Avalonia.Platform.Storage.FilePickerFileType("M3U8") { Patterns = ["*.m3u8"] },
                new Avalonia.Platform.Storage.FilePickerFileType("PLS") { Patterns = ["*.pls"] },
                new Avalonia.Platform.Storage.FilePickerFileType("XSPF") { Patterns = ["*.xspf"] },
            ],
        });
        if (file is null)
        {
            return;
        }

        var path = file.Path.LocalPath;
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".pls": PlaylistExporter.ExportPLS(path, "OrgZ Library", tracks); break;
            case ".xspf": PlaylistExporter.ExportXSPF(path, "OrgZ Library", tracks); break;
            default: PlaylistExporter.ExportM3U8(path, "OrgZ Library", tracks); break;
        }

        _log.Information("Exported library: {Count} tracks -> {Path}", tracks.Count, path);
        UpdateMainStatus($"Exported {tracks.Count} tracks to {Path.GetFileName(path)}.");
    }

    /// <summary>Row menu > Rating: the rating goes to every selected track.</summary>
    internal void SetRating(IReadOnlyList<MediaItem> items, int? rating)
    {
        foreach (var item in items)
        {
            SetRating(item, rating);
        }
    }

    internal void SetRating(MediaItem item, int? rating)
    {
        if (item.Kind != MediaKind.Music)
        {
            return;
        }

        item.Rating = rating;
        MediaCache.SetRating(item.Id, rating);
        PersistRatingToTag(item);
    }

    /// <summary>
    /// Ratings ride in the file too (POPM / vorbis RATING) - library.db is a cache, not
    /// the only copy. Local library files only: a device or share track's bytes belong to
    /// their own store, and streams have no file.
    /// </summary>
    private static void PersistRatingToTag(MediaItem item)
    {
        if (item.Kind is not (MediaKind.Music or MediaKind.Audiobook) || item.Source != null || string.IsNullOrEmpty(item.FilePath))
        {
            return;
        }

        var path = item.FilePath;
        var rating = item.Rating;
        TaskObserver.FireAndForget(Task.Run(() => Services.TagRating.WriteToFile(path, rating)), "rating tag write");
    }

    /// <summary>
    /// Deletes an audiobook from disk, with confirmation. A book in the managed
    /// .audiobooks/{Author}/{Title}/ layout deletes as a whole - every chapter/part file, however
    /// many rows it spans - because that's the unit the user thinks in; a loose audiobook file
    /// anywhere else deletes alone. The store's Downloaded state reads from disk, so the book
    /// flips back to Download on its next detail open.
    /// </summary>
    internal async Task DeleteAudiobookFromDiskAsync(MediaItem item)
    {
        if (item.Kind != MediaKind.Audiobook || string.IsNullOrEmpty(item.FilePath))
        {
            return;
        }

        var bookDir = AudiobookDetector.BookFolderFor(item.FilePath);
        var bookName = !string.IsNullOrWhiteSpace(item.Album) ? item.Album : (item.Title ?? item.FileName ?? "this audiobook");
        var fileCount = bookDir is not null && Directory.Exists(bookDir)
            ? Directory.EnumerateFiles(bookDir, "*.*", SearchOption.AllDirectories).Count(FileScanner.IsSupportedExtension)
            : 1;

        var dialog = new Views.ConfirmDialog(
            "Remove from Library",
            $"Remove “{bookName}” from your library?\n\nThis permanently deletes {fileCount} file(s) from disk. It cannot be undone.",
            "Delete");
        if (!await dialog.ShowDialog<bool>(_window))
        {
            return;
        }

        List<string> deleted;
        try
        {
            deleted = AudiobookDownloadService.DeleteFromDisk(item.FilePath);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Audiobook delete failed for {Path}", item.FilePath);
            UpdateMainStatus($"Couldn't delete {bookName} — {ex.Message}");
            return;
        }

        // Drop the matching rows immediately (the folder watcher would also catch up, but the
        // grid shouldn't show ghost rows for however long that takes) and their cache entries.
        var deletedPaths = new HashSet<string>(deleted, StringComparer.OrdinalIgnoreCase);
        var removedItems = _allItems.Where(i => IsLocalLibraryFile(i) && deletedPaths.Contains(i.FilePath!)).ToList();
        foreach (var removed in removedItems)
        {
            _allItems.Remove(removed);
        }
        await Task.Run(() => MediaCache.RemoveLibraryFiles(removedItems.Select(i => i.Id)));
        RefreshAllPlaylistConfigs();
        ApplyFilter();
        UpdateMainStatus($"Deleted {bookName} — {deleted.Count} file(s) removed.");
    }

    /// <summary>
    /// Removes a local library file for good: confirm, delete from disk, drop the rows. One
    /// gesture, one meaning across every kind (Fox's spec) - an audiobook scopes to its whole
    /// book folder, music to the single file. Only local library files route through here;
    /// device tracks have Remove from iPod and CD tracks never carry the command. The old
    /// ignore-based soft remove is retired (the Ignored view still shows and restores anything
    /// ignored before the change).
    /// </summary>
    /// <summary>
    /// Bulk remove: one confirmation for the whole selection, then per-file deletes and a
    /// single cache/playlist/view refresh. Audiobooks are excluded from bulk (they're
    /// folder-level deletions with their own flow) - a single-item selection still routes
    /// through the singular path so its wording and audiobook handling stay intact.
    /// </summary>
    internal async Task RemoveFromLibraryAsync(IReadOnlyList<MediaItem> items)
    {
        var deletable = items.Where(IsLocalLibraryFile).ToList();
        if (deletable.Count == 0)
        {
            return;
        }

        if (deletable.Count == 1)
        {
            await RemoveFromLibraryAsync(deletable[0]);
            return;
        }

        deletable.RemoveAll(i => i.Kind == MediaKind.Audiobook);
        if (deletable.Count == 0)
        {
            return;
        }

        var confirm = new Views.ConfirmDialog(
            "Remove from Library",
            $"Remove {Count(deletable.Count, "track")} from your library?\n\nThis permanently deletes the files from disk. It cannot be undone.",
            "Delete");
        if (!await confirm.ShowDialog<bool>(_window))
        {
            return;
        }

        var removedIds = new List<string>();
        foreach (var item in deletable)
        {
            try
            {
                File.Delete(item.FilePath!);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Library file delete failed for {Path}", item.FilePath);
                continue;
            }

            _allItems.Remove(item);
            removedIds.Add(item.Id);
        }

        if (removedIds.Count == 0)
        {
            UpdateMainStatus("Couldn't delete the selected tracks.");
            return;
        }

        try
        {
            await Task.Run(() => MediaCache.RemoveLibraryFiles([.. removedIds]));
            RefreshAllPlaylistConfigs();
            ApplyFilter();
            UpdateMainStatus($"Deleted {Count(removedIds.Count, "track")}.");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Post-delete cleanup failed for bulk removal");
            UpdateMainStatus($"Deleted {Count(removedIds.Count, "track")}, but library cleanup hit an error.");
        }
    }

    internal async Task RemoveFromLibraryAsync(MediaItem item)
    {
        if (!IsLocalLibraryFile(item))
        {
            return;
        }

        if (item.Kind == MediaKind.Audiobook)
        {
            await DeleteAudiobookFromDiskAsync(item);
            return;
        }

        var title = !string.IsNullOrWhiteSpace(item.Title) ? item.Title : item.FileName ?? "this track";
        var dialog = new Views.ConfirmDialog(
            "Remove from Library",
            $"Remove “{title}” from your library?\n\nThis permanently deletes the file from disk. It cannot be undone.",
            "Delete");
        if (!await dialog.ShowDialog<bool>(_window))
        {
            return;
        }

        try
        {
            File.Delete(item.FilePath!);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Library file delete failed for {Path}", item.FilePath);
            UpdateMainStatus($"Couldn't delete {title} — {ex.Message}");
            return;
        }

        _allItems.Remove(item);
        try
        {
            await Task.Run(() => MediaCache.RemoveLibraryFiles([item.Id]));
            RefreshAllPlaylistConfigs();
            ApplyFilter();
            UpdateMainStatus($"Deleted {title}.");
        }
        catch (Exception ex)
        {
            // The file is already off disk and out of the live list; a cache/playlist cleanup
            // failure must not crash the async-void caller - log and let the next scan reconcile.
            _log.Error(ex, "Post-delete cleanup failed for {Path}", item.FilePath);
            UpdateMainStatus($"Deleted {title}, but library cleanup hit an error.");
        }
    }

    /// <summary>
    /// Clears the ignored flag on the item. It re-appears in its natural view (Music, Favorites, etc.).
    /// Playlist memberships are NOT restored - they were deleted at ignore time.
    /// </summary>
    /// <summary>
    /// Sets the iTunes tick on a whole selection and persists it. Mixed selections all
    /// become <paramref name="isChecked"/> - the menu item says what it will do.
    /// </summary>
    internal void SetChecked(IReadOnlyList<MediaItem> items, bool isChecked)
    {
        foreach (var item in items)
        {
            item.IsChecked = isChecked;
            MediaCache.SetIgnored(item.Id, !isChecked);
        }
    }

    private static string SanitizeFolderName(string s) => Helpers.SafeName.For(s, Helpers.SafeName.Style.ReplaceTrimTrailing);

    /// <summary>Removes a book everywhere: its files from disk, its library rows, and its acquisition record.</summary>
    internal async Task DeleteOwnedBook(OwnedBook? book)
    {
        if (book is null)
        {
            return;
        }

        // Files + library rows (only when something is actually downloaded).
        if (book.Chapters.Count > 0)
        {
            var deleted = await Task.Run(() => Services.Audiobooks.AudiobookDownloadService.DeleteFromDisk(book.Chapters[0].FilePath!));
            foreach (var item in _allItems.Where(i => i.FilePath is { } p && deleted.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList())
            {
                _allItems.Remove(item);
            }
            await Task.Run(() => MediaCache.RemoveLibraryFiles(deleted));
        }

        // The record itself - a deliberate "remove this book", so it's forgotten even if store-sourced.
        if (book.SourceKey is { } key)
        {
            Services.Media.AcquisitionStore.Release(Models.AcquiredMediaKind.Audiobook, key);
        }

        ApplyFilter();
        Audiobooks.RefreshOwned();
        UpdateData();
    }

    [RelayCommand]
    /// <summary>
    /// Routes a favorite flip to the store that can actually hold it: bundled stations
    /// have no Media row (the UPDATE would hit zero rows and the flag would evaporate
    /// at restart), so theirs goes to the RadioState overlay.
    /// </summary>
    private void PersistFavorite(MediaItem item)
    {
        if (item.Kind == MediaKind.Radio && item.Source != "user")
        {
            RadioStore.SetRadioFavorite(item.Id, item.IsFavorite);
            return;
        }

        MediaCache.SetFavorite(item.Id, item.IsFavorite);
        ExportFavoritesFile();
    }

    internal void ToggleFavorite(MediaItem? station)
    {
        if (station == null)
        {
            return;
        }

        station.IsFavorite = !station.IsFavorite;
        PersistFavorite(station);

        // Same stale-cache hole as playlists: switching views never bumps the version, so the
        // Favorites cache must die now or the next visit serves the pre-toggle list.
        InvalidateView("Favorites");

        // Only rebuild the list when viewing Favorites (item may need to appear/disappear)
        if (SelectedSidebarItem?.IsFavorites == true)
        {
            var scrollAnchor = GetScrollAnchor?.Invoke();
            ApplyFilter();
            RestoreScrollAnchor?.Invoke(scrollAnchor);
        }
    }

    /// <summary>
    /// Adds an item to Favorites (idempotent - never un-favorites). Favorites is a pseudo-playlist,
    /// so it lives in the "Add to Playlist >" submenu; the ADD semantic there must not toggle.
    /// </summary>
    internal void AddToFavorites(MediaItem? item)
    {
        if (item is null || item.IsFavorite)
        {
            return;
        }
        item.IsFavorite = true;
        PersistFavorite(item);
        InvalidateView("Favorites");   // see ToggleFavorite - a view switch alone reuses stale caches
        if (SelectedSidebarItem?.IsFavorites == true)
        {
            ApplyFilter();
        }
    }
}
