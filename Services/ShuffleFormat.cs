// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Text;

namespace OrgZ.Services;

/// <summary>
/// The FAT32 file system an iPod Shuffle gives itself when it is restored, rebuilt byte for byte.
///
/// Captured off a Shuffle 1G straight after an iTunes restore (512 MB, partition at sector 45):
/// <list type="bullet">
/// <item>Boot sector: jump <c>EB 3E 90</c>, name <c>MSWIN4.1</c>, 512-byte sectors, 8 per cluster, 32 reserved,
/// two copies of the file table, media <c>F8</c>, root folder at cluster 2, the FSInfo sector at 1 and a
/// copy of the boot sector at 6. Drive number <c>80</c>, extended signature <c>29</c>, and - unlike every
/// desktop formatter - no boot code, a volume ID of zero and a label field of zero bytes.</item>
/// <item>File table size from Microsoft's FAT32 formula (986 sectors for 1,010,385), so the same rule gives
/// the right layout on any capacity.</item>
/// <item>FSInfo carries its signatures with the free count and next free cluster unknown; the third boot sector
/// only its signature. The copies at 7 and 8 match.</item>
/// <item>First table entries <c>0FFFFFF8 FFFFFFFF 0FFFFFFF</c> (the last ends the root folder), the rest zero.</item>
/// <item>An empty root folder. The name (<c>IPOD</c> after a restore) is a label entry added afterwards.</item>
/// </list>
/// Only the boot area, both file tables and the root folder's cluster are written, as a restore does -
/// the rest of the drive is left as it lies and simply becomes free space.
/// </summary>
public static class ShuffleFormat
{
    public const int SectorSize = 512;
    public const int ReservedSectors = 32;
    public const int FatCount = 2;
    public const uint RootCluster = 2;

    /// <summary>Where everything lands for a volume of <paramref name="totalSectors"/>.</summary>
    public readonly record struct Layout(uint TotalSectors, byte SectorsPerCluster, uint FatSectors, uint DataStartSector, uint ClusterCount);

    public static Layout LayoutFor(uint totalSectors)
    {
        // Microsoft's cluster size table for FAT32 (fatgen103): 8 sectors up to 8 GB, then doubling.
        byte spc = totalSectors switch
        {
            <= 16_777_216 => 8,
            <= 33_554_432 => 16,
            <= 67_108_864 => 32,
            _ => 64,
        };

        // fatgen103's file table size: over-reserves by at most a sector, never under-reserves.
        uint tmp1 = totalSectors - ReservedSectors;
        uint tmp2 = ((256u * spc) + FatCount) / 2;
        uint fatSectors = (tmp1 + tmp2 - 1) / tmp2;

        uint dataStart = ReservedSectors + (FatCount * fatSectors);
        uint clusters = (totalSectors - dataStart) / spc;
        return new Layout(totalSectors, spc, fatSectors, dataStart, clusters);
    }

    /// <summary>
    /// Writes the file system onto <paramref name="volume"/>, a stream over the partition (position 0 = its
    /// first sector). <paramref name="hiddenSectors"/> is the partition's start on the disk.
    /// <paramref name="sectorsPerTrack"/> and <paramref name="heads"/> only fill the old geometry fields,
    /// which nothing reads; a restore writes 45 and 218. <paramref name="label"/> becomes the root folder's
    /// label entry, or none when null.
    /// </summary>
    public static Layout Write(Stream volume, uint totalSectors, uint hiddenSectors, string? label, DateTime now, ushort sectorsPerTrack = 45, ushort heads = 218)
    {
        var layout = LayoutFor(totalSectors);

        var boot = BootSector(layout, hiddenSectors, sectorsPerTrack, heads);
        var fsInfo = FsInfoSector();
        var third = new byte[SectorSize];
        third[510] = 0x55;
        third[511] = 0xAA;

        var reserved = new byte[ReservedSectors * SectorSize];
        boot.CopyTo(reserved, 0);
        fsInfo.CopyTo(reserved, 1 * SectorSize);
        third.CopyTo(reserved, 2 * SectorSize);
        boot.CopyTo(reserved, 6 * SectorSize);
        fsInfo.CopyTo(reserved, 7 * SectorSize);
        third.CopyTo(reserved, 8 * SectorSize);
        WriteAt(volume, 0, reserved);

        // Both file tables, a sector-aligned megabyte at a time.
        var chunk = new byte[2048 * SectorSize];
        for (int f = 0; f < FatCount; f++)
        {
            long start = ReservedSectors + ((long)f * layout.FatSectors);
            long remaining = layout.FatSectors;
            long sector = start;
            bool first = true;
            while (remaining > 0)
            {
                int count = (int)Math.Min(remaining, chunk.Length / SectorSize);
                Array.Clear(chunk);
                if (first)
                {
                    BitConverter.TryWriteBytes(chunk.AsSpan(0, 4), 0x0FFFFFF8u);
                    BitConverter.TryWriteBytes(chunk.AsSpan(4, 4), 0xFFFFFFFFu);
                    BitConverter.TryWriteBytes(chunk.AsSpan(8, 4), 0x0FFFFFFFu);   // root folder: one cluster, ends here
                    first = false;
                }
                WriteAt(volume, sector, chunk.AsSpan(0, count * SectorSize));
                sector += count;
                remaining -= count;
            }
        }

        var root = new byte[layout.SectorsPerCluster * SectorSize];
        if (!string.IsNullOrWhiteSpace(label))
        {
            LabelEntry(label, now).CopyTo(root, 0);
        }
        WriteAt(volume, layout.DataStartSector, root);

        volume.Flush();
        return layout;
    }

    internal static byte[] BootSector(Layout layout, uint hiddenSectors, ushort sectorsPerTrack, ushort heads)
    {
        var b = new byte[SectorSize];
        b[0] = 0xEB; b[1] = 0x3E; b[2] = 0x90;
        Encoding.ASCII.GetBytes("MSWIN4.1").CopyTo(b, 3);
        BitConverter.TryWriteBytes(b.AsSpan(11), (ushort)SectorSize);
        b[13] = layout.SectorsPerCluster;
        BitConverter.TryWriteBytes(b.AsSpan(14), (ushort)ReservedSectors);
        b[16] = FatCount;
        // 17: root entries, 19: 16-bit total, 22: 16-bit table size - all zero on FAT32
        b[21] = 0xF8;
        BitConverter.TryWriteBytes(b.AsSpan(24), sectorsPerTrack);
        BitConverter.TryWriteBytes(b.AsSpan(26), heads);
        BitConverter.TryWriteBytes(b.AsSpan(28), hiddenSectors);
        BitConverter.TryWriteBytes(b.AsSpan(32), layout.TotalSectors);
        BitConverter.TryWriteBytes(b.AsSpan(36), layout.FatSectors);
        // 40: flags (both tables mirrored), 42: version 0.0
        BitConverter.TryWriteBytes(b.AsSpan(44), RootCluster);
        BitConverter.TryWriteBytes(b.AsSpan(48), (ushort)1);   // FSInfo
        BitConverter.TryWriteBytes(b.AsSpan(50), (ushort)6);   // boot sector copy
        b[64] = 0x80;
        b[66] = 0x29;
        // 67: volume ID 0, 71: label bytes zero - as the Shuffle writes them
        Encoding.ASCII.GetBytes("FAT32   ").CopyTo(b, 82);
        b[510] = 0x55;
        b[511] = 0xAA;
        return b;
    }

    internal static byte[] FsInfoSector()
    {
        var s = new byte[SectorSize];
        Encoding.ASCII.GetBytes("RRaA").CopyTo(s, 0);
        Encoding.ASCII.GetBytes("rrAa").CopyTo(s, 484);
        // Free count and next free cluster both "unknown", as the Shuffle leaves them - the untouched copy at
        // sector 7 of a restored drive still reads that way; Windows counts the space itself on first mount.
        BitConverter.TryWriteBytes(s.AsSpan(488), 0xFFFFFFFFu);
        BitConverter.TryWriteBytes(s.AsSpan(492), 0xFFFFFFFFu);
        s[510] = 0x55;
        s[511] = 0xAA;
        return s;
    }

    /// <summary>A volume label entry: the name upper-cased and cut to FAT's 11 characters, as Windows writes one.</summary>
    internal static byte[] LabelEntry(string label, DateTime now)
    {
        var e = new byte[32];
        var name = new string(label.ToUpperInvariant().Where(c => c is >= ' ' and < (char)127 && !"\"*+,./:;<=>?[\\]|".Contains(c)).Take(11).ToArray());
        Encoding.ASCII.GetBytes(name.PadRight(11)).CopyTo(e, 0);
        e[11] = 0x08;
        ushort time = (ushort)((now.Hour << 11) | (now.Minute << 5) | (now.Second / 2));
        ushort date = (ushort)(((Math.Max(now.Year, 1980) - 1980) << 9) | (now.Month << 5) | now.Day);
        BitConverter.TryWriteBytes(e.AsSpan(22), time);
        BitConverter.TryWriteBytes(e.AsSpan(24), date);
        return e;
    }

    private static void WriteAt(Stream volume, long sector, ReadOnlySpan<byte> data)
    {
        volume.Position = sector * SectorSize;
        volume.Write(data);
    }
}
