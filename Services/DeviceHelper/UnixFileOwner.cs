// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Serilog;

namespace OrgZ.Services.DeviceHelper;

/// <summary>
/// Who owns a file on macOS and Linux. .NET has no API for this, so the answer comes from libc.
///
/// Linux uses <c>statx</c>: its result has one layout on every CPU. macOS uses <c>stat</c>, whose
/// result has one layout too, but only in the 64-bit-inode form. On Apple silicon that form is
/// the plain symbol; on Intel it is the <c>$INODE64</c> symbol, and the plain one fills an older,
/// different layout.
///
/// Every method returns null when the system cannot answer. Callers refuse on null.
/// </summary>
internal static class UnixFileOwner
{
    private static readonly ILogger _log = Logging.For("UnixFileOwner");

    /// <summary>The owner of a file and whether it is an ordinary file (not a folder, pipe or device).</summary>
    internal readonly record struct Info(uint Uid, bool IsRegularFile);

    private const int FileTypeMask = 0xF000;       // S_IFMT
    private const int RegularFile = 0x8000;        // S_IFREG

    // Linux: struct statx is 256 bytes. stx_mask u32 @0, stx_uid u32 @20, stx_mode u16 @28.
    private const int StatxSize = 256;
    private const int StatxMaskOffset = 0;
    private const int StatxUidOffset = 20;
    private const int StatxModeOffset = 28;
    private const int AtFdCwd = -100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x1;
    private const uint StatxMode = 0x2;
    private const uint StatxUid = 0x8;
    private const uint StatxWanted = StatxType | StatxMode | StatxUid;

    // macOS: struct stat is 144 bytes. st_mode u16 @4, st_uid u32 @16.
    private const int MacStatSize = 144;
    private const int MacStatModeOffset = 4;
    private const int MacStatUidOffset = 16;

    // macOS: struct statfs is 2168 bytes. f_flags u32 @64.
    private const int MacStatFsSize = 2168;
    private const int MacStatFsFlagsOffset = 64;
    private const uint MountIgnoresOwnership = 0x00200000;   // MNT_IGNORE_OWNERSHIP

    /// <summary>The owner of whatever <paramref name="path"/> leads to, with every link followed.</summary>
    internal static Info? Of(string path)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var buffer = new byte[StatxSize];
                return LinuxStatX(AtFdCwd, path, 0, StatxWanted, buffer) == 0 ? FromStatx(buffer) : null;
            }

            if (OperatingSystem.IsMacOS())
            {
                var buffer = new byte[MacStatSize];
                var result = IntelMac ? MacStatIntel(path, buffer) : MacStat(path, buffer);
                return result == 0 ? FromMacStat(buffer) : null;
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            _log.Warning(ex, "This system has no way to read a file's owner");
        }

        return null;
    }

    /// <summary>The owner of the file behind an open handle. A handle cannot be pointed elsewhere after it is open.</summary>
    internal static Info? Of(SafeFileHandle handle)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var buffer = new byte[StatxSize];
                return LinuxStatX(handle, string.Empty, AtEmptyPath, StatxWanted, buffer) == 0 ? FromStatx(buffer) : null;
            }

            if (OperatingSystem.IsMacOS())
            {
                var buffer = new byte[MacStatSize];
                var result = IntelMac ? MacFStatIntel(handle, buffer) : MacFStat(handle, buffer);
                return result == 0 ? FromMacStat(buffer) : null;
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            _log.Warning(ex, "This system has no way to read a file's owner");
        }

        return null;
    }

    /// <summary>
    /// The owner of <paramref name="path"/> as text, for the ownership rule to compare.
    ///
    /// A macOS volume can be mounted with ownership ignored (the default for an external drive).
    /// Every user of such a volume is treated as the owner of every file on it, but the root
    /// daemon still reads the number stored on the disk, which can belong to another computer.
    /// The honest answer there is the helper's owner: they can write the file themselves.
    /// </summary>
    internal static string? OwnerTextOf(string path, uint helperOwner)
    {
        if (Of(path) is not Info info)
        {
            return null;
        }

        var uid = info.Uid != helperOwner && IgnoresOwnership(path) ? helperOwner : info.Uid;
        return uid.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>True when <paramref name="path"/> is on a macOS volume mounted with ownership ignored.</summary>
    internal static bool IgnoresOwnership(string path)
        => MountFlagsOf(path) is uint flags && (flags & MountIgnoresOwnership) != 0;

    /// <summary>The mount flags of the volume that holds <paramref name="path"/>. macOS only; null elsewhere.</summary>
    internal static uint? MountFlagsOf(string path)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }

        try
        {
            var buffer = new byte[MacStatFsSize];
            var result = IntelMac ? MacStatFsIntel(path, buffer) : MacStatFs(path, buffer);
            return result == 0 ? BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(MacStatFsFlagsOffset)) : null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            _log.Warning(ex, "This system has no way to read a volume's mount flags");
            return null;
        }
    }

    /// <summary>The account this process acts as. 0 is root.</summary>
    internal static uint EffectiveUid() => GetEffectiveUid();

    private static bool IntelMac => RuntimeInformation.ProcessArchitecture == Architecture.X64;

    private static Info? FromStatx(byte[] buffer)
    {
        // The kernel reports which fields it filled. An owner it did not fill is not an owner.
        var mask = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(StatxMaskOffset));
        if ((mask & StatxWanted) != StatxWanted)
        {
            return null;
        }

        var uid = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(StatxUidOffset));
        var mode = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(StatxModeOffset));
        return new Info(uid, (mode & FileTypeMask) == RegularFile);
    }

    private static Info FromMacStat(byte[] buffer)
    {
        var uid = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(MacStatUidOffset));
        var mode = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(MacStatModeOffset));
        return new Info(uid, (mode & FileTypeMask) == RegularFile);
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUid();

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatX(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buffer);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatX(SafeFileHandle file, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buffer);

    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    private static extern int MacStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer);

    [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)]
    private static extern int MacStatIntel([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int MacFStat(SafeFileHandle file, byte[] buffer);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int MacFStatIntel(SafeFileHandle file, byte[] buffer);

    [DllImport("libc", EntryPoint = "statfs", SetLastError = true)]
    private static extern int MacStatFs([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer);

    [DllImport("libc", EntryPoint = "statfs$INODE64", SetLastError = true)]
    private static extern int MacStatFsIntel([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer);
}
