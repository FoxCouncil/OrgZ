// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;

namespace OrgZ.Tests;

/// <summary>
/// The calls OrgZ makes to macOS's own disk tools (<c>df</c>, <c>diskutil</c>), run for real.
/// They exist on macOS only, so the tests run there only.
/// </summary>
public class MacToolCallsTests
{
    private static void MacOnly() => Skip.IfNot(OperatingSystem.IsMacOS(), "df -P and diskutil are called on macOS only.");

    [SkippableFact]
    public void The_device_of_the_startup_volume_is_found()
    {
        MacOnly();

        var device = CdAudioService.ResolveMacBsdDevice("/");

        Assert.NotNull(device);
        Assert.StartsWith("/dev/disk", device);
    }

    [SkippableFact]
    public void A_folder_that_does_not_exist_has_no_device()
    {
        MacOnly();

        Assert.Null(CdAudioService.ResolveMacBsdDevice("/orgz-no-such-folder-" + Guid.NewGuid().ToString("N")));
    }

    [SkippableFact]
    public void Eject_of_a_volume_that_is_not_there_fails_with_the_tools_own_reason()
    {
        MacOnly();
        var clock = Stopwatch.StartNew();

        var ok = DeviceEjector.Eject("/Volumes/orgz-no-such-volume-" + Guid.NewGuid().ToString("N"), out var error);

        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error), "Eject failed and gave no reason");
        Assert.DoesNotContain("timed out", error);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Eject took {clock.Elapsed.TotalSeconds:0.0} s");
    }
}
