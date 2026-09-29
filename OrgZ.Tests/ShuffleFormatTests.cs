// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// Erase on a Shuffle reformats it exactly as the Shuffle formats itself on a restore. The expected bytes were
/// read off a Shuffle 1G (512 MB) straight after an iTunes restore.
/// </summary>
public class ShuffleFormatTests
{
    private const uint RestoredSectors = 1_010_385;
    private const uint RestoredStart = 45;

    /// <summary>Sector 0 of the restored drive up to the file system type; everything after it is zero until 55 AA.</summary>
    private static readonly byte[] RestoredBootHead = Convert.FromHexString(
        "eb3e904d5357494e342e3100020820000200000000f800002d00da002d000000d16a0f00da0300000000000002000000010006000000000000000000000000008000290000000000000000000000000000004641543332202020");

    /// <summary>A stream that keeps only the sectors written to it, so a half-gigabyte volume costs a few megabytes.</summary>
    private sealed class SparseVolume(long length) : Stream
    {
        private readonly Dictionary<long, byte[]> _sectors = [];

        public byte[] Sector(long n) => _sectors.TryGetValue(n, out var s) ? s : new byte[512];
        public bool Written(long n) => _sectors.ContainsKey(n);

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Assert.Equal(0, Position % 512);
            Assert.Equal(0, buffer.Length % 512);
            Assert.True(Position + buffer.Length <= length, "wrote past the end of the volume");
            for (int i = 0; i < buffer.Length; i += 512)
            {
                _sectors[(Position + i) / 512] = buffer.Slice(i, 512).ToArray();
            }
            Position += buffer.Length;
        }

        public override bool CanRead => false;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => length;
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static SparseVolume Format(string? label = null)
    {
        var volume = new SparseVolume(RestoredSectors * 512L);
        ShuffleFormat.Write(volume, RestoredSectors, RestoredStart, label, new DateTime(2026, 9, 12, 21, 30, 0));
        return volume;
    }

    [Fact]
    public void The_layout_matches_the_restored_drive()
    {
        var layout = ShuffleFormat.LayoutFor(RestoredSectors);

        Assert.Equal(8, layout.SectorsPerCluster);
        Assert.Equal(986u, layout.FatSectors);
        Assert.Equal(2004u, layout.DataStartSector);
        Assert.Equal(126_047u, layout.ClusterCount);   // the restored drive's used + free clusters, plus its root
    }

    [Fact]
    public void The_boot_sector_and_its_copy_are_byte_for_byte_the_restored_ones()
    {
        var volume = Format();

        var expected = new byte[512];
        RestoredBootHead.CopyTo(expected, 0);
        expected[510] = 0x55;
        expected[511] = 0xAA;

        Assert.Equal(expected, volume.Sector(0));
        Assert.Equal(expected, volume.Sector(6));
    }

    [Fact]
    public void The_other_reserved_sectors_match_the_restored_drive()
    {
        var volume = Format();

        var fsInfo = new byte[512];
        "RRaA"u8.CopyTo(fsInfo);
        "rrAa"u8.CopyTo(fsInfo.AsSpan(484));
        fsInfo.AsSpan(488, 8).Fill(0xFF);   // as the untouched copy at sector 7 reads
        fsInfo[510] = 0x55;
        fsInfo[511] = 0xAA;
        Assert.Equal(fsInfo, volume.Sector(1));
        Assert.Equal(fsInfo, volume.Sector(7));

        var signatureOnly = new byte[512];
        signatureOnly[510] = 0x55;
        signatureOnly[511] = 0xAA;
        Assert.Equal(signatureOnly, volume.Sector(2));
        Assert.Equal(signatureOnly, volume.Sector(8));

        foreach (var s in new[] { 3, 4, 5, 9, 31 })
        {
            Assert.True(volume.Written(s));
            Assert.All(volume.Sector(s), b => Assert.Equal(0, b));   // stale boot data is cleared, not left behind
        }
    }

    [Fact]
    public void Both_file_tables_start_with_the_restored_entries_and_are_otherwise_empty()
    {
        var volume = Format();
        var head = Convert.FromHexString("f8ffff0fffffffffffffff0f");

        foreach (long start in new long[] { 32, 32 + 986 })
        {
            var first = volume.Sector(start);
            Assert.Equal(head, first[..12]);
            Assert.All(first[12..], b => Assert.Equal(0, b));
            Assert.True(volume.Written(start + 985));
            Assert.All(volume.Sector(start + 985), b => Assert.Equal(0, b));
        }
        Assert.False(volume.Written(2004 + 8));   // nothing written past the root folder's cluster
    }

    [Fact]
    public void The_root_folder_is_empty_or_holds_just_the_name()
    {
        Assert.All(Format().Sector(2004), b => Assert.Equal(0, b));

        var named = Format("foxShuffle").Sector(2004);
        Assert.Equal("FOXSHUFFLE "u8.ToArray(), named[..11]);
        Assert.Equal(0x08, named[11]);
        Assert.All(named[32..], b => Assert.Equal(0, b));
    }
}
