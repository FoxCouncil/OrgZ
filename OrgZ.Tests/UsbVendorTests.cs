// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>Reading the USB vendor ID out of a Windows device instance id.</summary>
public class UsbVendorTests
{
    [Theory]
    [InlineData(@"USB\VID_05AC&PID_1300\5D5118EYRS9", 0x05AC)]                 // Shuffle 1G
    [InlineData(@"USB\VID_05AC&PID_1261\000A2700210D6089", 0x05AC)]            // Classic
    [InlineData(@"USB\vid_0781&pid_5583\4C530001", 0x0781)]                    // SanDisk, lowercase
    public void The_vendor_comes_from_the_VID_field(string instanceId, int expected)
    {
        Assert.Equal(expected, UsbVendor.ParseWindowsInstanceId(instanceId));
    }

    [Theory]
    [InlineData(@"USBSTOR\DISK&VEN_APPLE&PROD_IPOD&REV_2.70\000A27001019CF3E&0")]   // SCSI vendor string, not a USB VID
    [InlineData(@"USB\VID_ZZZZ&PID_0001\X")]
    [InlineData(@"USB\VID_05")]
    [InlineData("")]
    [InlineData(null)]
    public void Anything_without_a_readable_VID_is_null(string? instanceId)
    {
        Assert.Null(UsbVendor.ParseWindowsInstanceId(instanceId));
    }
}
