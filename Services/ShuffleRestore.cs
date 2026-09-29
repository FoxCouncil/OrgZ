// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OrgZ.Services;

/// <summary>
/// Erasing an iPod Shuffle the way a restore does: the drive is reformatted with the exact file system the
/// Shuffle makes for itself (<see cref="ShuffleFormat"/>), then set up fresh (<see cref="IPodSetup"/>). Deleting
/// files one by one leaves whatever format the drive had - including a desktop one the Shuffle's firmware
/// won't play from. The firmware itself is not touched; only iTunes can reinstall that.
///
/// Windows: the volume is opened directly, locked, dismounted and written. Removable drives need no
/// administrator rights for that. Other platforms can't open a mounted volume for writing without root,
/// so they aren't supported yet.
/// </summary>
public static class ShuffleRestore
{
    private static readonly Serilog.ILogger _log = Logging.For("ShuffleRestore");

    /// <summary>MBR partition type a restore leaves: FAT32 (0x0B). A desktop format may leave 0x0C instead.</summary>
    public const byte Fat32PartitionType = 0x0B;

    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>
    /// Reformats the Shuffle at <paramref name="mountPath"/>. Every handle OrgZ holds on the drive must be closed
    /// first. <paramref name="label"/> names the drive afterwards. Throws with a plain reason when the drive can't
    /// be taken - most often another program (Explorer, iTunes, an antivirus scan) has a file on it open.
    /// </summary>
    public static ShuffleFormat.Layout Format(string mountPath, string label)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Restoring an iPod Shuffle is only available on Windows for now.");
        }

        var volumePath = @"\\.\" + mountPath.TrimEnd('\\', '/');
        using var handle = CreateFileW(volumePath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new IOException($"Couldn't open {mountPath} for formatting.", new Win32Exception(Marshal.GetLastWin32Error()));
        }

        var partition = ReadPartition(handle);
        if (partition.StartSector > uint.MaxValue || partition.Sectors > uint.MaxValue || partition.Sectors < 66_600)
        {
            throw new InvalidOperationException($"{mountPath} isn't a size a Shuffle's file system fits ({partition.Sectors} sectors).");
        }

        LockAndDismount(handle, mountPath);
        try
        {
            // Not disposed: a FileStream closes the handle it wraps, and the handle still has to unlock the volume.
            var stream = new FileStream(handle, FileAccess.ReadWrite, 0, false);
            var layout = ShuffleFormat.Write(stream, (uint)partition.Sectors, (uint)partition.StartSector, label, DateTime.Now);

            if (partition.Type is { } type && type != Fat32PartitionType)
            {
                SetPartitionType(handle, mountPath, type);
            }

            _log.Information("Formatted {Mount} as a Shuffle: {Sectors} sectors from {Start}, {Spc} per cluster, file tables of {Fat} sectors, data at {Data}",
                mountPath, layout.TotalSectors, partition.StartSector, layout.SectorsPerCluster, layout.FatSectors, layout.DataStartSector);
            return layout;
        }
        finally
        {
            DeviceIoControl(handle, FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
    }

    /// <summary>Waits for Windows to mount the freshly formatted drive again.</summary>
    public static async Task<bool> WaitForMountAsync(string mountPath, TimeSpan timeout, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            try
            {
                var drive = new DriveInfo(mountPath);
                if (drive.IsReady && drive.DriveFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // not back yet
            }
            await Task.Delay(250, ct);
        }
        return false;
    }

    private readonly record struct PartitionInfo(long StartSector, long Sectors, byte? Type);

    private static PartitionInfo ReadPartition(SafeFileHandle handle)
    {
        var buffer = Marshal.AllocHGlobal(PartitionInfoExSize);
        try
        {
            if (!DeviceIoControl(handle, IOCTL_DISK_GET_PARTITION_INFO_EX, IntPtr.Zero, 0, buffer, PartitionInfoExSize, out _, IntPtr.Zero))
            {
                throw new IOException("Couldn't read the drive's partition.", new Win32Exception(Marshal.GetLastWin32Error()));
            }
            int style = Marshal.ReadInt32(buffer, 0);
            long start = Marshal.ReadInt64(buffer, 8);
            long length = Marshal.ReadInt64(buffer, 16);
            byte? type = style == PARTITION_STYLE_MBR ? Marshal.ReadByte(buffer, 32) : null;
            return new PartitionInfo(start / ShuffleFormat.SectorSize, length / ShuffleFormat.SectorSize, type);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void LockAndDismount(SafeFileHandle handle, string mountPath)
    {
        // Explorer and indexers let go of a volume when asked; give them a few seconds to do so.
        for (int attempt = 0; ; attempt++)
        {
            if (DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                break;
            }
            if (attempt >= 20)
            {
                throw new IOException($"Another program is using {mountPath}. Close anything showing files on it and try again.", new Win32Exception(Marshal.GetLastWin32Error()));
            }
            Thread.Sleep(250);
        }

        if (!DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            DeviceIoControl(handle, FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            throw new IOException($"Couldn't take {mountPath} offline for formatting.", new Win32Exception(Marshal.GetLastWin32Error()));
        }
    }

    private static void SetPartitionType(SafeFileHandle handle, string mountPath, byte current)
    {
        var buffer = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(buffer, Fat32PartitionType);
            if (DeviceIoControl(handle, IOCTL_DISK_SET_PARTITION_INFO, buffer, 1, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                _log.Information("Partition type on {Mount} set to 0x{New:X2} (was 0x{Old:X2})", mountPath, Fat32PartitionType, current);
            }
            else
            {
                // The drive still mounts and reads either way; only the byte differs from a restore.
                _log.Warning("Partition type on {Mount} left at 0x{Old:X2}: {Error}", mountPath, current, new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ── Win32 ──

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint OPEN_EXISTING = 3;
    private const uint FSCTL_LOCK_VOLUME = 0x00090018;
    private const uint FSCTL_UNLOCK_VOLUME = 0x0009001C;
    private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
    private const uint IOCTL_DISK_GET_PARTITION_INFO_EX = 0x00070048;
    private const uint IOCTL_DISK_SET_PARTITION_INFO = 0x0007C008;
    private const int PARTITION_STYLE_MBR = 0;
    private const int PartitionInfoExSize = 144;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, int nInBufferSize, IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);
}
