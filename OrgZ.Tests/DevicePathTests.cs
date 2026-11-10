// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Helpers;
using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// A device's database says where each track is, as text. That text is joined to the mount
/// folder to make a path on this computer, and "Remove from iPod" deletes the file at that path.
/// A database that says <c>..\..\somewhere</c> must never get a file on the computer deleted.
/// </summary>
public class DevicePathTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("orgz-devpath-").FullName;
    private readonly string _mount;
    private readonly string _outside;

    public DevicePathTests()
    {
        _mount = Directory.CreateDirectory(Path.Combine(_root, "ipod")).FullName;
        _outside = Path.Combine(_root, "thesis.docx");
        File.WriteAllText(_outside, "four years of work");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string Sep(string path) => path.Replace('/', Path.DirectorySeparatorChar);

    // ── Is this path on the device? ───────────────────────────

    [Fact]
    public void A_file_inside_the_mount_folder_is_on_the_device()
    {
        Assert.True(DevicePath.IsUnder(_mount, Path.Combine(_mount, Sep("iPod_Control/Music/F00/ABCD.mp3"))));
    }

    [Fact]
    public void The_mount_folder_itself_is_not_a_file_on_the_device()
    {
        Assert.False(DevicePath.IsUnder(_mount, _mount));
        Assert.False(DevicePath.IsUnder(_mount, _mount + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void A_path_that_climbs_out_with_dot_dot_is_not_on_the_device()
    {
        Assert.False(DevicePath.IsUnder(_mount, Path.Combine(_mount, Sep("iPod_Control/../../thesis.docx"))));
    }

    [Fact]
    public void A_sibling_folder_whose_name_starts_the_same_is_not_on_the_device()
    {
        // "…\ipod2" begins with "…\ipod" as text. It is a different folder.
        Assert.False(DevicePath.IsUnder(_mount, _mount + "2" + Path.DirectorySeparatorChar + "a.mp3"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void No_path_is_not_on_the_device(string? path)
    {
        Assert.False(DevicePath.IsUnder(_mount, path));
        Assert.False(DevicePath.IsUnder(path, Path.Combine(_mount, "a.mp3")));
    }

    [Fact]
    public void A_drive_root_mount_contains_its_files()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(DevicePath.IsUnder(@"E:\", @"E:\iPod_Control\Music\F00\ABCD.mp3"));
        Assert.False(DevicePath.IsUnder(@"E:\", @"C:\Users\me\thesis.docx"));
    }

    // ── Joining device text to the mount ──────────────────────

    [Fact]
    public void An_ordinary_location_resolves_inside_the_mount()
    {
        var resolved = DevicePath.ResolveUnder(_mount, "F00/ABCD.mp3");

        Assert.Equal(Path.Combine(_mount, Sep("F00/ABCD.mp3")), resolved);
    }

    [Theory]
    [InlineData("../thesis.docx")]
    [InlineData("F00/../../thesis.docx")]
    [InlineData("")]
    [InlineData(null)]
    public void A_location_that_leaves_the_mount_does_not_resolve(string? location)
    {
        Assert.Null(DevicePath.ResolveUnder(_mount, location));
    }

    [Fact]
    public void A_rooted_location_does_not_resolve()
    {
        Assert.Null(DevicePath.ResolveUnder(_mount, _outside));
    }

    // ── Deleting ──────────────────────────────────────────────

    [Fact]
    public void A_file_on_the_device_is_deleted()
    {
        var track = Path.Combine(_mount, "a.mp3");
        File.WriteAllText(track, "x");

        Assert.True(DevicePath.DeleteIfUnder(_mount, track));
        Assert.False(File.Exists(track));
    }

    [Fact]
    public void A_file_on_the_computer_is_never_deleted_on_a_devices_say_so()
    {
        var crafted = Path.Combine(_mount, "..", "thesis.docx");

        Assert.False(DevicePath.DeleteIfUnder(_mount, crafted));
        Assert.False(DevicePath.DeleteIfUnder(_mount, _outside));
        Assert.Equal("four years of work", File.ReadAllText(_outside));
    }

    [Fact]
    public void A_missing_file_on_the_device_is_not_an_error()
    {
        Assert.False(DevicePath.DeleteIfUnder(_mount, Path.Combine(_mount, "gone.mp3")));
    }

    // ── The iTunesDB location string ──────────────────────────

    [Fact]
    public void An_itunesdb_location_becomes_a_path_under_the_mount()
    {
        var path = ITunesDbReader.ConvertIPodPath(":iPod_Control:Music:F23:ABCD.mp3", _mount);

        Assert.Equal(Path.Combine(_mount, "iPod_Control", "Music", "F23", "ABCD.mp3"), path);
    }

    [Theory]
    [InlineData(":..:thesis.docx")]
    [InlineData(":iPod_Control:..:..:thesis.docx")]
    public void An_itunesdb_location_that_climbs_out_is_kept_on_the_device(string location)
    {
        var path = ITunesDbReader.ConvertIPodPath(location, _mount);

        Assert.True(DevicePath.IsUnder(_mount, path), path);
        Assert.Equal("thesis.docx", Path.GetFileName(path));
        Assert.False(File.Exists(path));
    }
}
