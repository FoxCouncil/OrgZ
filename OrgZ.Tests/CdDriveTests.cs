// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;

namespace OrgZ.Tests;

/// <summary>
/// What OrgZ asks an optical drive before it reads or burns a disc. The questions go to the
/// real drive of this computer where it has one (they are read-only), and to a drive that
/// does not exist everywhere. Reading a disc needs a disc, so that is not here.
/// </summary>
public class CdDriveTests
{
    /// <summary>A drive name that names no drive on this system.</summary>
    private static DriveInfo NoSuchDrive()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new DriveInfo("/dev/sr97");
        }

        var inUse = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var free = Enumerable.Range('D', 23).Select(c => (char)c).FirstOrDefault(c => !inUse.Contains(c));
        Skip.If(free == default, "Every drive letter is in use.");
        return new DriveInfo(free + @":\");
    }

    [SkippableFact]
    public void A_drive_that_is_not_there_has_no_disc()
    {
        Assert.False(CdAudioService.DriveHasMedia(NoSuchDrive()));
    }

    [SkippableFact]
    public void A_drive_that_cannot_be_asked_is_taken_for_a_burner()
    {
        // The burn itself asks again and stops there. Hiding the Burn command from a real
        // recorder that could not be asked (a mounted data disc blocks the question) is the worse error.
        Assert.True(CdAudioService.IsAudioBurner(NoSuchDrive()));
    }

    [SkippableFact]
    public void A_drive_that_is_not_there_is_not_in_the_list_of_drives()
    {
        var missing = NoSuchDrive().Name;

        Assert.DoesNotContain(CdAudioService.GetAllCdDrives(), d => d.Name == missing);
        Assert.DoesNotContain(CdAudioService.GetCdDrivesWithMedia(), d => d.Name == missing);
    }

    [SkippableFact]
    public void The_optical_drive_of_this_computer_answers_at_once_and_the_same_each_time()
    {
        var drives = CdAudioService.GetAllCdDrives();
        Skip.If(drives.Count == 0, "This computer has no optical drive.");

        foreach (var drive in drives)
        {
            var clock = Stopwatch.StartNew();
            var hasDisc = CdAudioService.DriveHasMedia(drive);
            var burner = CdAudioService.IsAudioBurner(drive);
            var elapsed = clock.Elapsed;

            // The window asks these on a timer and before it opens a menu: a slow answer is a frozen menu.
            Assert.True(elapsed < TimeSpan.FromSeconds(5), $"{drive.Name} took {elapsed.TotalSeconds:0.0} s to answer");
            Assert.Equal(hasDisc, CdAudioService.DriveHasMedia(drive));
            Assert.Equal(burner, CdAudioService.IsAudioBurner(drive));
            Assert.Equal(hasDisc, CdAudioService.GetCdDrivesWithMedia().Any(d => d.Name == drive.Name));
        }
    }
}
