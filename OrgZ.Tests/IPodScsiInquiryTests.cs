// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Text;

namespace OrgZ.Tests;

/// <summary>
/// What OrgZ makes of the answers an iPod gives to its SCSI device-info commands. The
/// commands themselves need an iPod and administrator rights; the answers are documents in
/// three fixed forms (an Apple property list, "key: value" text, an ATA identify block), and
/// those are read here in the form the hardware sends them.
/// </summary>
public class IPodScsiInquiryTests
{
    // ── The device-info property list (VPD pages) ─────────────

    /// <summary>The document a Video 5.5G returns, with the document type line that names Apple's server.</summary>
    private const string DeviceInfo = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple Computer//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
        	<key>BuildID</key>
        	<string>0x0000B012</string>
        	<key>VisibleBuildID</key>
        	<string>0x0000B012</string>
        	<key>SerialNumber</key>
        	<string> 9C1234ABV9M </string>
        	<key>FireWireGUID</key>
        	<string>000A270015D35366</string>
        	<key>FamilyID</key>
        	<integer>6</integer>
        	<key>UpdaterFamilyID</key>
        	<integer>25</integer>
        	<key>BatteryLevel</key>
        	<real>0.87</real>
        	<key>SQLiteDB</key>
        	<false/>
        	<key>PodcastsSupported</key>
        	<true/>
        	<key>AudioCodecs</key>
        	<dict>
        		<key>MP3</key>
        		<dict>
        			<key>MaximumSampleRate</key>
        			<integer>48000</integer>
        		</dict>
        	</dict>
        	<key>ImageSpecifications</key>
        	<array>
        		<dict>
        			<key>FormatId</key>
        			<integer>1028</integer>
        		</dict>
        	</array>
        	<key>VolumeFormat</key>
        	<string>FAT32</string>
        </dict>
        </plist>
        """;

    [Fact]
    public void The_device_info_document_gives_its_plain_values_by_name()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var fields = IPodScsiInquiry.ParsePlist(DeviceInfo);

        Assert.NotNull(fields);
        Assert.Equal("0x0000B012", fields["BuildID"]);
        Assert.Equal("9C1234ABV9M", fields["SerialNumber"]);   // the padding around a value is not part of it
        Assert.Equal("000A270015D35366", fields["FireWireGUID"]);
        Assert.Equal("6", fields["FamilyID"]);
        Assert.Equal("0.87", fields["BatteryLevel"]);
        Assert.Equal("false", fields["SQLiteDB"]);
        Assert.Equal("true", fields["PodcastsSupported"]);
        Assert.Equal("FAT32", fields["VolumeFormat"]);

        // The document names a file on Apple's server. It is not fetched: an iPod is read with no network.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Reading the document took {clock.Elapsed.TotalSeconds:0.0} s");
    }

    [Fact]
    public void A_list_or_a_group_inside_the_document_is_passed_over_and_the_value_after_it_keeps_its_own_name()
    {
        var fields = IPodScsiInquiry.ParsePlist(DeviceInfo)!;

        Assert.False(fields.ContainsKey("AudioCodecs"));
        Assert.False(fields.ContainsKey("ImageSpecifications"));
        Assert.False(fields.ContainsKey("MaximumSampleRate"));   // a value inside a group is not a value of the device
        Assert.False(fields.ContainsKey("FormatId"));
        Assert.Equal("FAT32", fields["VolumeFormat"]);            // the first value after the list
    }

    [Fact]
    public void Names_are_found_in_any_letter_case()
    {
        var fields = IPodScsiInquiry.ParsePlist(DeviceInfo)!;

        Assert.Equal(fields["FireWireGUID"], fields["firewireguid"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<plist version=\"1.0\"><dict><key>BuildID</key><string>0x0000B012")]   // cut off, as a short read gives it
    [InlineData("<plist version=\"1.0\"><array/></plist>")]
    [InlineData("iPod_Control")]
    public void A_document_that_is_cut_off_or_is_not_a_device_info_document_gives_nothing(string answer)
    {
        Assert.Null(IPodScsiInquiry.ParsePlist(answer));
    }

    // ── The "key: value" text (vendor command 0xC6, and the SysInfo file) ──

    private static byte[] SysInfoBlob(string text, int padding = 64) => [.. Encoding.ASCII.GetBytes(text), .. new byte[padding]];

    [Fact]
    public void The_key_value_text_gives_each_value_by_name_and_stops_at_the_padding()
    {
        var blob = SysInfoBlob("BoardHwName: iPod M26\r\npszSerialNumber: 4H51234ABCD\nModelNumStr: MA446\nFirewireGuid: 0x000A270015D35366\nbuildID: 0x0000B012 (1.3)\nvisibleBuildID: 0x0000B012 (1.3)\n");
        Encoding.ASCII.GetBytes("Junk: after the padding\n").CopyTo(blob, blob.Length - 30);

        var (fields, text) = IPodScsiInquiry.ParseAppleSysInfoBlob(blob);

        Assert.Equal("iPod M26", fields["BoardHwName"]);
        Assert.Equal("4H51234ABCD", fields["pszSerialNumber"]);
        Assert.Equal("MA446", fields["ModelNumStr"]);
        Assert.Equal("0x000A270015D35366", fields["FirewireGuid"]);
        Assert.Equal("0x0000B012 (1.3)", fields["visibleBuildID"]);
        Assert.False(fields.ContainsKey("Junk"));
        Assert.EndsWith("visibleBuildID: 0x0000B012 (1.3)\n", text);
    }

    [Fact]
    public void A_line_with_no_value_or_no_name_is_not_a_field()
    {
        var (fields, _) = IPodScsiInquiry.ParseAppleSysInfoBlob(SysInfoBlob("ModelNumStr:\n: MA446\nno colon here\n\nRegionCode: LL(0x0001)\n"));

        Assert.Equal(["RegionCode"], fields.Keys);
        Assert.Equal("LL(0x0001)", fields["RegionCode"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void An_answer_that_is_all_padding_or_too_short_gives_no_fields(int length)
    {
        var (fields, text) = IPodScsiInquiry.ParseAppleSysInfoBlob(new byte[length]);

        Assert.Empty(fields);
        Assert.Equal(string.Empty, text);
    }

    // ── The ATA identify block (hard-disk iPods) ──────────────

    /// <summary>Writes text into an identify block the way ATA stores it: each pair of characters swapped, padded with spaces.</summary>
    private static void PutAtaText(byte[] block, int offset, int length, string text)
    {
        var padded = text.PadRight(length);
        for (var i = 0; i < length; i += 2)
        {
            block[offset + i] = (byte)padded[i + 1];
            block[offset + i + 1] = (byte)padded[i];
        }
    }

    [Fact]
    public void The_identify_block_of_an_iPod_hard_disk_gives_serial_firmware_and_model()
    {
        // The 30 GB Toshiba drive of a Video 5G.
        var block = new byte[512];
        PutAtaText(block, 20, 20, "66DL4231T");
        PutAtaText(block, 46, 8, "JC100A");
        PutAtaText(block, 54, 40, "TOSHIBA MK3008GAL");

        var fields = IPodScsiInquiry.ParseAtaIdentify(block);

        Assert.Equal("66DL4231T", fields["AtaSerialNumber"]);
        Assert.Equal("JC100A", fields["AtaFirmwareRev"]);
        Assert.Equal("TOSHIBA MK3008GAL", fields["AtaModelNumber"]);
    }

    [Theory]
    [InlineData(512)]   // an empty block: a flash iPod answers with zeros
    [InlineData(60)]    // a short read: the model field is past its end
    [InlineData(0)]
    public void An_identify_block_that_is_empty_or_too_short_gives_only_the_fields_it_holds(int length)
    {
        var block = new byte[length];
        if (length >= 40)
        {
            PutAtaText(block, 20, 20, "66DL4231T");
        }

        var fields = IPodScsiInquiry.ParseAtaIdentify(block);

        Assert.Equal(length >= 40 ? ["AtaSerialNumber"] : [], fields.Keys);
    }

    // ── The iPod software version from the build id ───────────

    private static Dictionary<string, string> Fields(params (string Key, string Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void The_version_of_a_Video_5_5G_is_read_from_its_build_id()
    {
        var version = IPodScsiInquiry.ExtractOsVersion(IPodScsiInquiry.ParsePlist(DeviceInfo)!, "Video 5.5G", out var detail);

        Assert.Equal("1.3", version);
        Assert.Contains("VisibleBuildID = 0x0000B012 (0x0000B012) -> 1.3", detail);
    }

    [Fact]
    public void The_build_id_the_user_sees_wins_over_the_internal_one()
    {
        // A 4G reports 3.1.1 to the user while its internal build is another number.
        var version = IPodScsiInquiry.ExtractOsVersion(Fields(("BuildID", "0x04218000"), ("VisibleBuildID", "0x03118000")), generation: null, out _);

        Assert.Equal("3.1.1", version);
    }

    [Theory]
    [InlineData("0x03118000", "3.1.1")]   // hexadecimal, as the property list gives it
    [InlineData("51478528", "3.1.1")]     // the same number in decimal
    [InlineData("1.0.2", "1.0.2")]        // a Nano that reports the version itself
    [InlineData("2.0", "2.0")]
    public void A_build_id_in_each_form_an_iPod_reports_gives_the_version(string reported, string expected)
    {
        Assert.Equal(expected, IPodScsiInquiry.ExtractOsVersion(Fields(("VisibleBuildID", reported)), generation: null, out _));
    }

    [Fact]
    public void A_build_id_that_is_not_in_the_table_gives_no_version_and_says_what_to_add()
    {
        var version = IPodScsiInquiry.ExtractOsVersion(Fields(("VisibleBuildID", "0x0000C123")), "Classic 6G", out var detail);

        Assert.Null(version);
        Assert.Contains("MISS", detail);
        Assert.Contains("\"Classic 6G\"", detail);
        Assert.Contains("0x0000C123", detail);
    }

    [Fact]
    public void An_unknown_visible_build_id_falls_back_to_the_internal_one()
    {
        var version = IPodScsiInquiry.ExtractOsVersion(Fields(("VisibleBuildID", "0x0000C123"), ("BuildID", "0x02308000")), "Classic 6G", out _);

        Assert.Equal("2.3", version);
    }

    [Theory]
    [InlineData("not a number", "(unparseable)")]
    [InlineData("0xZZ", "(unparseable)")]
    public void A_build_id_that_is_not_a_number_gives_no_version(string reported, string note)
    {
        var version = IPodScsiInquiry.ExtractOsVersion(Fields(("BuildID", reported)), "Video 5G", out var detail);

        Assert.Null(version);
        Assert.Contains(note, detail);
    }

    [Fact]
    public void A_device_that_reports_no_build_id_gives_no_version_and_says_so()
    {
        var version = IPodScsiInquiry.ExtractOsVersion(Fields(("SerialNumber", "9C1234ABV9M"), ("BuildID", "  ")), "Video 5G", out var detail);

        Assert.Null(version);
        Assert.Contains("no VisibleBuildID / BuildID present", detail);
    }

    // ── The command itself, where no iPod is ──────────────────

    [Theory]
    [InlineData("")]
    [InlineData("F")]
    [InlineData("/media/ipod")]
    [InlineData("FF:")]
    public void A_path_that_is_not_a_drive_letter_is_refused_with_a_reason(string path)
    {
        var fields = IPodScsiInquiry.TryReadDeviceInfo(path, out var xml, out var diagnostic);

        Assert.Null(fields);
        Assert.Equal(string.Empty, xml);
        Assert.Contains(OperatingSystem.IsWindows() ? "invalid drive letter" : "not supported on this platform", diagnostic);
    }

    [SkippableFact]
    public void A_drive_letter_with_no_drive_gives_nothing_and_a_reason()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Drive letters are a Windows thing.");
        var inUse = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var free = Enumerable.Range('D', 23).Select(c => (char)c).FirstOrDefault(c => !inUse.Contains(c));
        Skip.If(free == default, "Every drive letter is in use.");

        var fields = IPodScsiInquiry.TryReadDeviceInfo(free + @":\", out _, out var diagnostic);

        Assert.Null(fields);
        Assert.Contains($"SCSI INQUIRY attempt on {free}:", diagnostic);
        Assert.DoesNotContain("resolved to PhysicalDrive", diagnostic);
    }
}
