// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// Eject on Linux. No test here has a real device or a real udisks2: the commands go to
/// stand-in programs that record how they were called. What a real udisks2 does with those
/// commands is checked by hand on a Linux desktop.
/// </summary>
public sealed class LinuxEjectTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("orgz-eject-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // The mount table of a desktop with an iPod plugged in: two of its partitions mounted by
    // udisks2 (one name with a space), a second USB disk, an SD card, and the system's own.
    private const string MountInfo = """
        22 28 0:21 / /sys rw,nosuid,nodev,noexec,relatime shared:7 - sysfs sysfs rw
        28 1 259:2 / / rw,relatime shared:1 - ext4 /dev/nvme0n1p2 rw,errors=remount-ro
        31 28 259:1 / /boot/efi rw,relatime shared:13 - vfat /dev/nvme0n1p1 rw,fmask=0077
        96 28 0:45 / /run/user/1000 rw,nosuid,nodev,relatime shared:52 - tmpfs tmpfs rw,size=1629476k
        410 28 8:18 / /media/fox/FOX\040IPOD rw,nosuid,nodev,relatime shared:211 - vfat /dev/sdb2 rw,uid=1000,gid=1000,flush
        411 28 8:19 / /media/fox/extra rw,nosuid,nodev,relatime shared:212 - vfat /dev/sdb3 rw,uid=1000,gid=1000,flush
        420 28 8:33 / /media/fox/BACKUP rw,nosuid,nodev,relatime shared:220 - exfat /dev/sdc1 rw,uid=1000,gid=1000
        430 28 179:1 / /media/fox/CARD rw,nosuid,nodev,relatime shared:230 - vfat /dev/mmcblk0p1 rw,uid=1000,gid=1000
        440 28 0:60 / /media/fox/share rw,relatime shared:240 - cifs //nas/music rw
        """;

    private static List<string> Commands(List<LinuxEject.Step>? steps)
        => steps?.Select(s => $"{s.Program} {string.Join(' ', s.Arguments)}{(s.Required ? "" : " (may fail)")}").ToList() ?? [];

    // ── The mount table ───────────────────────────────────────

    [Fact]
    public void A_mount_point_with_a_space_is_read_as_the_folder_name_it_is()
    {
        var mounts = LinuxEject.Mounts(MountInfo);

        Assert.Contains(("/media/fox/FOX IPOD", "/dev/sdb2"), mounts);
        Assert.Contains(("/", "/dev/nvme0n1p2"), mounts);
        Assert.Equal(9, mounts.Count);
    }

    [SkippableFact]
    public void The_mount_table_of_this_computer_is_read()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux only: /proc/self/mountinfo");

        var mounts = LinuxEject.Mounts(File.ReadAllText("/proc/self/mountinfo"));

        Assert.Contains(mounts, m => m.MountPoint == "/");
        Assert.All(mounts, m => Assert.StartsWith("/", m.MountPoint));
    }

    // ── Which disk a partition is on ──────────────────────────

    [Theory]
    [InlineData("/dev/sdb2", "/dev/sdb")]
    [InlineData("/dev/sdb", "/dev/sdb")]
    [InlineData("/dev/sdaa11", "/dev/sdaa")]
    [InlineData("/dev/vda1", "/dev/vda")]
    [InlineData("/dev/mmcblk0p1", "/dev/mmcblk0")]
    [InlineData("/dev/mmcblk0", "/dev/mmcblk0")]
    [InlineData("/dev/nvme0n1p2", "/dev/nvme0n1")]
    [InlineData("/dev/nvme0n1", "/dev/nvme0n1")]
    [InlineData("/dev/loop3p1", "/dev/loop3")]
    [InlineData("/dev/loop3", "/dev/loop3")]
    [InlineData("/dev/sr0", "/dev/sr0")]
    public void The_disk_of_a_partition_by_name(string device, string disk)
    {
        Assert.Equal(disk, LinuxEject.WholeDiskByName(device));
    }

    [SkippableFact]
    public void The_disk_of_a_partition_from_the_kernels_record()
    {
        Skip.If(OperatingSystem.IsWindows(), "Needs symbolic links as the kernel makes them");

        // /sys/class/block/<name> is a link into the device tree, where a partition's folder
        // lies inside its disk's folder and holds a file named "partition".
        var disk = Path.Combine(_dir, "devices", "usb1", "block", "sdb");
        Directory.CreateDirectory(Path.Combine(disk, "sdb2"));
        File.WriteAllText(Path.Combine(disk, "sdb2", "partition"), "2\n");
        var classBlock = Path.Combine(_dir, "class", "block");
        Directory.CreateDirectory(classBlock);
        Directory.CreateSymbolicLink(Path.Combine(classBlock, "sdb"), disk);
        Directory.CreateSymbolicLink(Path.Combine(classBlock, "sdb2"), Path.Combine(disk, "sdb2"));

        Assert.Equal("/dev/sdb", LinuxEject.WholeDiskFromSysfs("/dev/sdb2", classBlock));
        Assert.Equal("/dev/sdb", LinuxEject.WholeDiskFromSysfs("/dev/sdb", classBlock));
        Assert.Null(LinuxEject.WholeDiskFromSysfs("/dev/sdz9", classBlock));
    }

    // ── The commands ──────────────────────────────────────────

    [Fact]
    public void A_device_is_unmounted_partition_by_partition_and_then_powered_off()
    {
        var (steps, error) = LinuxEject.Plan("/media/fox/FOX IPOD", MountInfo, LinuxEject.WholeDiskByName);

        Assert.Null(error);
        Assert.Equal(["udisksctl unmount -b /dev/sdb2", "udisksctl unmount -b /dev/sdb3", "udisksctl power-off -b /dev/sdb (may fail)"], Commands(steps));
    }

    [Fact]
    public void Another_disk_is_left_alone()
    {
        var (steps, _) = LinuxEject.Plan("/media/fox/CARD/", MountInfo, LinuxEject.WholeDiskByName);

        Assert.Equal(["udisksctl unmount -b /dev/mmcblk0p1", "udisksctl power-off -b /dev/mmcblk0 (may fail)"], Commands(steps));
    }

    [Fact]
    public void A_disc_drive_is_ejected_by_its_device_node()
    {
        var (steps, error) = LinuxEject.Plan("/dev/sr0", MountInfo, LinuxEject.WholeDiskByName);

        Assert.Null(error);
        Assert.Equal(["eject /dev/sr0"], Commands(steps));
    }

    [Theory]
    [InlineData("/media/fox/GONE", "it is not mounted")]
    [InlineData("/media/fox/share", "//nas/music is not a removable device")]
    [InlineData("/run/user/1000", "tmpfs is not a removable device")]
    public void A_folder_that_is_not_a_mounted_device_gets_no_commands(string target, string reason)
    {
        var (steps, error) = LinuxEject.Plan(target, MountInfo, LinuxEject.WholeDiskByName);

        Assert.Null(steps);
        Assert.Equal(reason, error);
    }

    // ── Running them ──────────────────────────────────────────

    /// <summary>
    /// Puts stand-ins for udisksctl and eject in a folder. Each writes how it was called to
    /// calls.log; one fails when a file named fail-&lt;its first argument&gt; is beside it.
    /// </summary>
    private string StandIns()
    {
        var folder = Path.Combine(_dir, "bin");
        Directory.CreateDirectory(folder);

        foreach (var name in (string[])["udisksctl", "eject"])
        {
            var script = Path.Combine(folder, name);
            File.WriteAllText(script, string.Join('\n',
                "#!/bin/sh",
                "here=$(dirname \"$0\")",
                $"echo \"{name} $*\" >> \"$here/calls.log\"",
                "if [ -f \"$here/fail-$1\" ]; then",
                "  cat \"$here/fail-$1\" >&2",
                "  exit 1",
                "fi",
                "exit 0",
                ""));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        return folder;
    }

    private string MountInfoFile()
    {
        var path = Path.Combine(_dir, "mountinfo");
        File.WriteAllText(path, MountInfo);
        return path;
    }

    private static string[] Calls(string folder)
        => File.Exists(Path.Combine(folder, "calls.log")) ? File.ReadAllLines(Path.Combine(folder, "calls.log")) : [];

    [SkippableFact]
    public void Eject_runs_the_commands_in_order()
    {
        Skip.If(OperatingSystem.IsWindows(), "The stand-in programs are shell scripts");
        var bin = StandIns();

        var ok = LinuxEject.Eject("/media/fox/FOX IPOD", out var error, MountInfoFile(), bin);

        Assert.True(ok, error);
        Assert.Null(error);
        Assert.Equal(["udisksctl unmount -b /dev/sdb2", "udisksctl unmount -b /dev/sdb3", "udisksctl power-off -b /dev/sdb"], Calls(bin));
    }

    [SkippableFact]
    public void A_failed_unmount_stops_the_eject_and_gives_the_programs_own_reason()
    {
        Skip.If(OperatingSystem.IsWindows(), "The stand-in programs are shell scripts");
        var bin = StandIns();
        File.WriteAllText(Path.Combine(bin, "fail-unmount"), "Error unmounting /dev/sdb2: target is busy\n");

        var ok = LinuxEject.Eject("/media/fox/FOX IPOD", out var error, MountInfoFile(), bin);

        Assert.False(ok);
        Assert.Equal("Error unmounting /dev/sdb2: target is busy", error);

        // Nothing after the failure: a disk with a mounted partition is not powered off.
        Assert.Equal(["udisksctl unmount -b /dev/sdb2"], Calls(bin));
    }

    [SkippableFact]
    public void A_disk_that_cannot_be_powered_off_is_still_ejected_once_it_is_unmounted()
    {
        Skip.If(OperatingSystem.IsWindows(), "The stand-in programs are shell scripts");
        var bin = StandIns();
        File.WriteAllText(Path.Combine(bin, "fail-power-off"), "Error powering off drive: not supported\n");

        var ok = LinuxEject.Eject("/media/fox/CARD", out var error, MountInfoFile(), bin);

        Assert.True(ok, error);
        Assert.Equal(["udisksctl unmount -b /dev/mmcblk0p1", "udisksctl power-off -b /dev/mmcblk0"], Calls(bin));
    }

    [SkippableFact]
    public void A_disc_drive_gets_the_eject_program()
    {
        Skip.If(OperatingSystem.IsWindows(), "The stand-in programs are shell scripts");
        var bin = StandIns();

        var ok = LinuxEject.Eject("/dev/sr0", out var error, MountInfoFile(), bin);

        Assert.True(ok, error);
        Assert.Equal(["eject /dev/sr0"], Calls(bin));
    }

    [Fact]
    public void A_computer_without_udisks_says_so()
    {
        // An empty folder: the program is not there, on any system.
        var empty = Path.Combine(_dir, "none");
        Directory.CreateDirectory(empty);

        var ok = LinuxEject.Eject("/media/fox/FOX IPOD", out var error, MountInfoFile(), empty);

        Assert.False(ok);
        Assert.Equal("udisksctl is not installed (package udisks2)", error);
    }

    [SkippableFact]
    public void The_app_s_eject_reaches_this_code_on_Linux()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux only");

        // A folder that is not a mount point, read against this computer's real mount table.
        var ok = DeviceEjector.Eject(_dir, out var error);

        Assert.False(ok);
        Assert.Equal("it is not mounted", error);
    }
}
