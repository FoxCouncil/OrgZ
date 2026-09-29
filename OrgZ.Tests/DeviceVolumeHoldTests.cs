// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// On Windows a device's volume is held only while OrgZ writes to it. Held the rest of the time, the open
/// handle blocked an iTunes restore (error 1418), a format and a disk check.
/// </summary>
public class DeviceVolumeHoldTests : IDisposable
{
    private readonly string _mount = Path.Combine(Path.GetTempPath(), $"orgz-hold-{Guid.NewGuid():N}");

    public DeviceVolumeHoldTests() => Directory.CreateDirectory(_mount);

    public void Dispose()
    {
        DeviceVolumeHold.Release(_mount);
        try { Directory.Delete(_mount, true); } catch { }
    }

    [Fact]
    public void A_connected_device_is_not_held_while_nothing_is_writing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        DeviceVolumeHold.Acquire(_mount);

        Assert.False(DeviceVolumeHold.IsHeld(_mount));
    }

    [Fact]
    public void A_write_holds_the_volume_until_it_ends_and_nested_writes_share_the_hold()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var outer = DeviceVolumeHold.During(_mount);
        Assert.True(DeviceVolumeHold.IsHeld(_mount));

        using (DeviceVolumeHold.During(_mount))
        {
            Assert.True(DeviceVolumeHold.IsHeld(_mount));
        }
        Assert.True(DeviceVolumeHold.IsHeld(_mount));   // the sync around it is still going

        outer.Dispose();
        Assert.False(DeviceVolumeHold.IsHeld(_mount));
        outer.Dispose();                                 // ending twice changes nothing
        Assert.False(DeviceVolumeHold.IsHeld(_mount));
    }

    [Fact]
    public void An_eject_during_a_write_lets_go_and_the_write_ending_later_is_harmless()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var write = DeviceVolumeHold.During(_mount);
        DeviceVolumeHold.Release(_mount);
        Assert.False(DeviceVolumeHold.IsHeld(_mount));

        using (DeviceVolumeHold.During(_mount))
        {
            write.Dispose();                             // the old write ending must not drop the new one's hold
            Assert.True(DeviceVolumeHold.IsHeld(_mount));
        }
        Assert.False(DeviceVolumeHold.IsHeld(_mount));
    }
}
