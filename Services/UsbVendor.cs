// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

#if WINDOWS
using System.Management;
#endif

namespace OrgZ.Services;

/// <summary>
/// The USB vendor ID of the device behind a mounted volume.
///
/// The marker folders (<c>iPod_Control</c>, <c>.rockbox</c>) say what software put on a drive, not what the
/// drive is. A freshly restored iPod is a blank FAT32 volume with neither, and was invisible to OrgZ until it
/// rebooted and rebuilt them. The USB vendor ID says it's Apple hardware from the moment it mounts, whatever
/// the volume holds. It is also the right signal for flash-modded iPods: an iFlash board sits on the IDE side,
/// so the SCSI vendor string reads "iFlash" while the USB device is still the iPod's own (VID 0x05AC).
/// </summary>
public static class UsbVendor
{
    private static readonly Serilog.ILogger _log = Logging.For("UsbVendor");

    public const int Apple = 0x05AC;

    /// <summary>The USB vendor ID behind <paramref name="drive"/>, or null when it isn't a USB device or can't be read.</summary>
    public static int? For(DriveInfo drive)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return ForWindows(drive);
            }
            if (OperatingSystem.IsMacOS())
            {
                return ForMac(drive);
            }
            if (OperatingSystem.IsLinux())
            {
                return ForLinux(drive);
            }
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "USB vendor lookup failed for {Drive}", drive.Name);
        }
        return null;
    }

    public static bool IsApple(DriveInfo drive) => For(drive) == Apple;

    /// <summary>Pulls the vendor out of a Windows USB instance id: <c>USB\VID_05AC&amp;PID_1300\...</c>.</summary>
    internal static int? ParseWindowsInstanceId(string? instanceId)
    {
        if (string.IsNullOrEmpty(instanceId))
        {
            return null;
        }
        var i = instanceId.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
        if (i < 0 || i + 8 > instanceId.Length)
        {
            return null;
        }
        return int.TryParse(instanceId.AsSpan(i + 4, 4), System.Globalization.NumberStyles.HexNumber, null, out var vid) ? vid : null;
    }

    // ── Windows: volume -> disk (WMI) -> parent USB device (CfgMgr32) ──

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static int? ForWindows(DriveInfo drive)
    {
#if WINDOWS
        var letter = drive.Name.TrimEnd('\\', '/');

        // A volume that can't be read has no partition to walk from. The volume still knows which disk
        // it sits on, and the disk knows its USB parent.
        if (!drive.IsReady)
        {
            return DiskNumberOf(letter) is { } number ? VendorOfDisk(number) : null;
        }

        using var partitions = new ManagementObjectSearcher($"ASSOCIATORS OF {{Win32_LogicalDisk.DeviceID='{letter}'}} WHERE AssocClass = Win32_LogicalDiskToPartition");
        foreach (ManagementObject partition in partitions.Get())
        {
            using var disks = new ManagementObjectSearcher($"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partition["DeviceID"]}'}} WHERE AssocClass = Win32_DiskDriveToDiskPartition");
            foreach (ManagementObject disk in disks.Get())
            {
                // The disk is USBSTOR\DISK&VEN_APPLE&... - its VEN_ is the SCSI inquiry vendor, which an
                // iFlash board rewrites. The USB device one level up carries the real VID.
                var diskId = disk["PNPDeviceID"]?.ToString();
                for (var id = diskId; id is not null; id = ParentInstanceId(id))
                {
                    if (id.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) && ParseWindowsInstanceId(id) is { } vid)
                    {
                        return vid;
                    }
                }
            }
        }
#endif
        return null;
    }

#if WINDOWS
    private const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, IntPtr inBuffer, uint inSize, byte[] outBuffer, uint outSize, out uint returned, IntPtr overlapped);

    /// <summary>The physical disk number behind a drive letter, asked of the volume itself. Opened with no
    /// access rights, so it works without admin and without the disk being readable.</summary>
    private static int? DiskNumberOf(string letter)
    {
        using var handle = CreateFileW($@"\\.\{letter}", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return null;
        }
        var number = new byte[12];   // STORAGE_DEVICE_NUMBER: DeviceType, DeviceNumber, PartitionNumber
        return DeviceIoControl(handle, IOCTL_STORAGE_GET_DEVICE_NUMBER, IntPtr.Zero, 0, number, (uint)number.Length, out _, IntPtr.Zero)
            ? BitConverter.ToInt32(number, 4)
            : null;
    }

    /// <summary>The USB vendor of physical disk <paramref name="number"/>.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static int? VendorOfDisk(int number)
    {
        using var disks = new ManagementObjectSearcher($"SELECT PNPDeviceID FROM Win32_DiskDrive WHERE Index = {number}");
        foreach (ManagementObject disk in disks.Get())
        {
            for (var id = disk["PNPDeviceID"]?.ToString(); id is not null; id = ParentInstanceId(id))
            {
                if (id.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) && ParseWindowsInstanceId(id) is { } vid)
                {
                    return vid;
                }
            }
        }
        return null;
    }
#endif

    private const int CR_SUCCESS = 0;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, int uFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, int uFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_IDW(uint dnDevInst, StringBuilder buffer, int bufferLen, int uFlags);

    private static string? ParentInstanceId(string instanceId)
    {
        if (CM_Locate_DevNodeW(out var node, instanceId, 0) != CR_SUCCESS || CM_Get_Parent(out var parent, node, 0) != CR_SUCCESS)
        {
            return null;
        }
        var sb = new StringBuilder(512);
        return CM_Get_Device_IDW(parent, sb, sb.Capacity, 0) == CR_SUCCESS ? sb.ToString() : null;
    }

    // ── macOS: mount -> BSD name -> owning IOUSBHostDevice's idVendor ──

    private static int? ForMac(DriveInfo drive)
    {
        var owner = DeviceFingerprint.OwningMacUsbDevice(drive.RootDirectory.FullName.TrimEnd('/'));
        if (owner is null)
        {
            return null;
        }
        foreach (var (key, value) in DeviceFingerprint.PlistDictEntries(owner))
        {
            if (key == "idVendor" && int.TryParse(value.Value, out var vid))
            {
                return vid;
            }
        }
        return null;
    }

    // ── Linux: mount -> block device -> sysfs parents until idVendor ──

    private static int? ForLinux(DriveInfo drive)
    {
        var mount = drive.RootDirectory.FullName.TrimEnd('/');
        string? device = null;
        foreach (var line in File.ReadLines("/proc/mounts"))
        {
            var parts = line.Split(' ');
            if (parts.Length > 1 && parts[1].Replace("\\040", " ") == mount)
            {
                device = parts[0];
                break;
            }
        }
        if (device is null || !device.StartsWith("/dev/", StringComparison.Ordinal))
        {
            return null;
        }

        var sysPath = Path.Combine("/sys/class/block", Path.GetFileName(device));
        var dir = new DirectoryInfo(sysPath).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? sysPath;
        for (var current = new DirectoryInfo(dir); current is not null; current = current.Parent)
        {
            var vendorFile = Path.Combine(current.FullName, "idVendor");
            if (File.Exists(vendorFile))
            {
                return int.TryParse(File.ReadAllText(vendorFile).Trim(), System.Globalization.NumberStyles.HexNumber, null, out var vid) ? vid : null;
            }
        }
        return null;
    }
}
