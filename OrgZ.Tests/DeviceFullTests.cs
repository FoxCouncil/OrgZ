// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// A full iPod says so. Before this, a sync onto a full device reported a stack trace for every track it
/// tried, and kept trying after the first one couldn't fit.
/// </summary>
public class DeviceFullTests
{
    [Fact]
    public void Windows_and_unix_out_of_room_errors_are_recognised()
    {
        Assert.True(IPodTrackImporter.IsDeviceFull(new IOException("There is not enough space on the disk.") { HResult = unchecked((int)0x80070070) }));
        Assert.True(IPodTrackImporter.IsDeviceFull(new IOException("full") { HResult = unchecked((int)0x80070027) }));
        Assert.True(IPodTrackImporter.IsDeviceFull(new IOException("No space left on device") { HResult = 28 }));
    }

    [Fact]
    public void It_is_found_through_the_layers_a_sync_wraps_it_in()
    {
        var full = new IOException("full") { HResult = unchecked((int)0x80070070) };
        Assert.True(IPodTrackImporter.IsDeviceFull(new InvalidOperationException("adding track", new AggregateException(full).InnerException)));
        Assert.True(IPodTrackImporter.IsDeviceFull(new InvalidOperationException("adding track", full)));
    }

    [Fact]
    public void Other_failures_are_not_mistaken_for_it()
    {
        Assert.False(IPodTrackImporter.IsDeviceFull(new IOException("The device is not ready.") { HResult = unchecked((int)0x80070015) }));
        Assert.False(IPodTrackImporter.IsDeviceFull(new UnauthorizedAccessException()));
        Assert.False(IPodTrackImporter.IsDeviceFull(null));
    }
}
