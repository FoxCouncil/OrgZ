// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Security.AccessControl;
using System.Security.Principal;
using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// The walk that finds a player's music. A folder that cannot be opened must be stepped over.
/// When it ended the walk instead, every file in the folders after it went unseen, and the scan
/// pruned those files' cache rows as if they had been deleted from the device.
/// </summary>
public class FilesystemLibraryScannerWalkTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("orgz-walk-").FullName;
    private string? _locked;

    public void Dispose()
    {
        if (_locked is not null)
        {
            Unlock(_locked);
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string AddTrack(string folder, string name)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, folder)).FullName;
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, "not really audio");
        return path;
    }

    /// <summary>Makes a folder impossible to list for the account running the test.</summary>
    private void Lock(string directory)
    {
        _locked = directory;

        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var info = new DirectoryInfo(directory);
            var security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
            info.SetAccessControl(security);
        }
        else
        {
            File.SetUnixFileMode(directory, UnixFileMode.None);
        }
    }

    private static void Unlock(string directory)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var identity = WindowsIdentity.GetCurrent();
                var info = new DirectoryInfo(directory);
                var security = info.GetAccessControl();
                security.RemoveAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
                info.SetAccessControl(security);
            }
            else
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool CanList(string directory)
    {
        try
        {
            _ = Directory.GetFiles(directory);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public void Every_audio_file_in_every_folder_is_found()
    {
        var a = AddTrack("Artist A", "one.mp3");
        var b = AddTrack(Path.Combine("Artist B", "Album"), "two.flac");
        AddTrack("Artist B", "cover.jpg");

        var found = FilesystemLibraryScanner.EnumerateAudioFiles(_root);

        Assert.Equal(new[] { a, b }.Order(), found.Order());
    }

    [SkippableFact]
    public void A_folder_that_cannot_be_opened_does_not_hide_the_folders_after_it()
    {
        var before = AddTrack("A first", "one.mp3");
        AddTrack("B locked", "hidden.mp3");
        var after = AddTrack("C last", "three.mp3");

        var locked = Path.Combine(_root, "B locked");
        Lock(locked);

        // An account that can list it anyway (root, or an administrator holding backup rights)
        // cannot show the fault at all.
        Skip.If(CanList(locked), "this account can list a folder it was denied");

        var found = FilesystemLibraryScanner.EnumerateAudioFiles(_root);

        Assert.Contains(before, found);
        Assert.Contains(after, found);
        Assert.DoesNotContain(found, f => f.EndsWith("hidden.mp3", StringComparison.Ordinal));
    }

    [Fact]
    public void Music_in_a_hidden_folder_is_found()
    {
        // A player keeps its music in hidden folders (iPod_Control on a FAT volume).
        var track = AddTrack("iPod_Control", "F00.mp3");
        var folder = Path.GetDirectoryName(track)!;

        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(folder, File.GetAttributes(folder) | FileAttributes.Hidden | FileAttributes.System);
        }

        Assert.Contains(track, FilesystemLibraryScanner.EnumerateAudioFiles(_root));
    }
}
