// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// iPod setup: telling a new or restored iPod from a set-up one the way iTunes does, and setting it up -
/// the <c>frpd</c> prefs record, the plist beside it, and an empty database - without ever touching one
/// that is already set up or has content.
/// </summary>
[Collection("Settings")]
public class IPodSetupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"orgz-setup-{Guid.NewGuid():N}");
    private readonly string _settings = Path.Combine(Path.GetTempPath(), $"orgz-setup-settings-{Guid.NewGuid():N}");

    private string ITunesDir => Path.Combine(_root, "iPod_Control", "iTunes");
    private string Prefs => Path.Combine(ITunesDir, "iTunesPrefs");

    public IPodSetupTests()
    {
        Directory.CreateDirectory(ITunesDir);
        Directory.CreateDirectory(Path.Combine(_root, "iPod_Control", "Music"));
        Directory.CreateDirectory(_settings);
        Settings.OverrideSettingsDirectory(_settings);
    }

    public void Dispose()
    {
        Settings.OverrideSettingsDirectory(null);
        try { Directory.Delete(_root, true); } catch { }
        try { Directory.Delete(_settings, true); } catch { }
    }

    /// <summary>The 36-byte prefs a restore leaves behind (captured off a restored Shuffle 1G).</summary>
    private void WriteRestoredPrefs() => File.WriteAllBytes(Prefs, Convert.FromHexString("000000000100000000000001000000000000000000000000000000000000000000000000"));

    private ConnectedDevice Device(string generation, string? guid = null) => new()
    {
        MountPath = _root,
        DeviceType = DeviceType.StockIPod,
        Name = "IPOD",
        IpodGeneration = generation,
        FireWireGuid = guid,
    };

    // ── knowing the state ──

    [Fact]
    public void No_prefs_or_the_restore_blank_is_not_set_up()
    {
        Assert.False(IPodSetup.IsSetUp(_root));
        WriteRestoredPrefs();
        Assert.False(IPodSetup.IsSetUp(_root));
    }

    [Fact]
    public void A_full_frpd_record_is_set_up()
    {
        File.WriteAllBytes(Prefs, IPodSetup.BuildPrefs(new byte[8], new byte[8], new byte[8], "u", "c"));
        Assert.True(IPodSetup.IsSetUp(_root));
    }

    // ── the record ──

    [Fact]
    public void The_prefs_record_carries_the_library_the_names_and_disk_use()
    {
        var library = Convert.FromHexString("1122334455667788");
        var prefs = IPodSetup.BuildPrefs(library, Convert.FromHexString("AABBCCDDEEFF0011"), Convert.FromHexString("0102030405060708"), "fox", "foxdesk");

        Assert.Equal(1232, prefs.Length);
        Assert.Equal("frpd"u8.ToArray(), prefs[..4]);
        Assert.Equal(library, prefs[0x0C..0x14]);
        Assert.Equal(library, prefs[0x60..0x68]);   // iTunes writes the owner twice
        Assert.Equal(1, prefs[0x1F]);               // disk use on
        Assert.Equal("fox"u8.ToArray(), prefs[0x180..0x183]);
        Assert.Equal("FOXDESK"u8.ToArray(), prefs[0x1C0..0x1C7]);
    }

    [Fact]
    public void The_plist_embeds_the_same_record()
    {
        var prefs = IPodSetup.BuildPrefs(new byte[8], new byte[8], new byte[8], "u", "c");
        var plist = IPodSetup.BuildPlist(prefs);

        var data = plist[(plist.IndexOf("<data>", StringComparison.Ordinal) + 6)..plist.IndexOf("</data>", StringComparison.Ordinal)];
        Assert.Equal(prefs, Convert.FromBase64String(string.Concat(data.Where(c => !char.IsWhiteSpace(c)))));
        Assert.Contains("<key>MusicTrackIDs</key>", plist);
        Assert.Contains("<string>12.13.10</string>", plist);
    }

    // ── setting up ──

    [Fact]
    public void A_restored_Shuffle_is_set_up_with_an_empty_database_owned_by_this_library()
    {
        WriteRestoredPrefs();

        Assert.True(IPodSetup.PrepareIfNeeded(Device("Shuffle 1G")));

        Assert.True(IPodSetup.IsSetUp(_root));
        Assert.True(File.Exists(Path.Combine(ITunesDir, "iTunesPrefs.plist")));
        Assert.Equal(18, new FileInfo(Path.Combine(ITunesDir, "iTunesSD")).Length);   // header, zero tracks

        var prefs = File.ReadAllBytes(Prefs);
        var db = ITunesDbChunkTree.Parse(File.ReadAllBytes(Path.Combine(ITunesDir, "iTunesDB")));
        Assert.Equal(prefs[0x0C..0x14], db.Root.Header[0x24..0x2C]);   // the database names the same owner, where iTunes does

        // Running again changes nothing.
        var before = File.GetLastWriteTimeUtc(Prefs);
        Assert.False(IPodSetup.PrepareIfNeeded(Device("Shuffle 1G")));
        Assert.Equal(before, File.GetLastWriteTimeUtc(Prefs));
    }

    [Fact]
    public void A_Shuffle_gets_the_empty_database_iTunes_writes()
    {
        WriteRestoredPrefs();
        IPodSetup.PrepareIfNeeded(Device("Shuffle 1G"));

        var bytes = File.ReadAllBytes(Path.Combine(ITunesDir, "iTunesDB"));
        var db = ITunesDbChunkTree.Parse(bytes);
        Assert.Equal(0x73, BitConverter.ToInt32(bytes, 0x10));                        // iTunes 12's database version
        Assert.Equal(244, db.Root.Header.Length);
        Assert.Equal([4, 1, 3, 2, 9], db.Root.Children.Select(c => BitConverter.ToInt32(c.Header, 12)).ToArray());

        Assert.Equal("IPOD", ITunesDbReader.TryReadDeviceName(Path.Combine(ITunesDir, "iTunesDB")));   // the master playlist is named after the iPod
        ITunesDbReader.ReadAll(bytes, _root, out var tracks, out _);
        Assert.Empty(tracks);
        Assert.Equal(ITunesDbChunkTree.Serialize(db), bytes);                             // OrgZ reads and rewrites it unchanged
    }

    [Fact]
    public void Every_iPod_this_install_sets_up_belongs_to_the_same_library()
    {
        WriteRestoredPrefs();
        IPodSetup.PrepareIfNeeded(Device("Shuffle 1G"));
        var first = File.ReadAllBytes(Prefs)[0x0C..0x14];

        File.Delete(Path.Combine(ITunesDir, "iTunesDB"));
        WriteRestoredPrefs();
        IPodSetup.PrepareIfNeeded(Device("Shuffle 1G"));

        Assert.Equal(first, File.ReadAllBytes(Prefs)[0x0C..0x14]);
    }

    [Fact]
    public void A_blank_volume_gets_the_same_skeleton_iTunes_lays_down()
    {
        Directory.Delete(Path.Combine(_root, "iPod_Control"), true);   // a freshly formatted volume

        Assert.True(IPodSetup.PrepareIfNeeded(Device("Shuffle 1G")));

        Assert.All(Enumerable.Range(0, 50), i => Assert.True(Directory.Exists(Path.Combine(_root, "iPod_Control", "Music", $"F{i:00}"))));
        var control = new FileInfo(Path.Combine(ITunesDir, "iTunesControl"));
        Assert.Equal(384 * 1024, control.Length);
        Assert.All(File.ReadAllBytes(control.FullName), b => Assert.Equal(0, b));
        Assert.True(IPodSetup.IsSetUp(_root));
    }

    [Fact]
    public void A_Classic_is_set_up_with_a_signed_database()
    {
        WriteRestoredPrefs();

        Assert.True(IPodSetup.PrepareIfNeeded(Device("Classic 7G", "000A2700DEADBEEF")));

        var bytes = File.ReadAllBytes(Path.Combine(ITunesDir, "iTunesDB"));
        Assert.Equal(1, bytes[0x30]);   // hash58 scheme stamped, so the firmware will accept it
        Assert.False(File.Exists(Path.Combine(ITunesDir, "iTunesSD")));   // only Shuffles play from one
    }

    [Fact]
    public void A_Classic_whose_GUID_is_unknown_is_left_looking_new()
    {
        WriteRestoredPrefs();

        Assert.False(IPodSetup.PrepareIfNeeded(Device("Classic 7G", guid: null)));

        Assert.False(IPodSetup.IsSetUp(_root));   // no claim written without a database behind it
        Assert.False(File.Exists(Path.Combine(ITunesDir, "iTunesDB")));
    }

    [Fact]
    public void An_iPod_whose_model_is_unknown_is_left_looking_new()
    {
        WriteRestoredPrefs();

        Assert.False(IPodSetup.PrepareIfNeeded(Device(generation: null!)));

        Assert.False(IPodSetup.IsSetUp(_root));   // no ownership claim without a database behind it
        Assert.False(File.Exists(Path.Combine(ITunesDir, "iTunesDB")));
    }

    [Fact]
    public void An_existing_database_is_never_replaced()
    {
        WriteRestoredPrefs();
        var existing = Path.Combine(ITunesDir, "iTunesDB");
        File.WriteAllBytes(existing, [9, 9, 9, 9]);

        IPodSetup.PrepareIfNeeded(Device("Video 5.5G"));

        Assert.Equal([9, 9, 9, 9], File.ReadAllBytes(existing));
    }

    [Fact]
    public void A_set_up_iPod_with_no_database_gets_one_owned_by_whoever_the_prefs_name()
    {
        var owner = Convert.FromHexString("0909090909090909");
        File.WriteAllBytes(Prefs, IPodSetup.BuildPrefs(owner, new byte[8], new byte[8], "someone", "elsewhere"));

        Assert.True(IPodSetup.PrepareIfNeeded(Device("Shuffle 1G")));

        var db = ITunesDbChunkTree.Parse(File.ReadAllBytes(Path.Combine(ITunesDir, "iTunesDB")));
        Assert.Equal(owner, db.Root.Header[0x24..0x2C]);
        Assert.True(File.Exists(Path.Combine(ITunesDir, "iTunesSD")));
        Assert.Equal(owner, File.ReadAllBytes(Prefs)[0x0C..0x14]);   // the existing owner kept, not replaced
    }

    [Fact]
    public void A_half_set_up_iPod_is_left_alone_while_iTunes_holds_it()
    {
        File.WriteAllBytes(Prefs, IPodSetup.BuildPrefs(new byte[8], new byte[8], new byte[8], "u", "c"));
        File.WriteAllBytes(Path.Combine(ITunesDir, "iTunesLock"), []);

        Assert.False(IPodSetup.PrepareIfNeeded(Device("Shuffle 1G")));
        Assert.False(File.Exists(Path.Combine(ITunesDir, "iTunesDB")));
    }

    [Fact]
    public void Syncing_to_a_newly_set_up_iPod_leaves_no_backups_of_its_empty_database()
    {
        WriteRestoredPrefs();
        IPodSetup.PrepareIfNeeded(Device("Shuffle 1G"));

        // Two syncs in a row: the second finds tracks the first put there, which are still only ours.
        var dbPath = Path.Combine(ITunesDir, "iTunesDB");
        for (uint i = 1; i <= 2; i++)
        {
            ShuffleSdWriter.Write(ITunesDir, [new ShuffleSdTrack($":iPod_Control:Music:F00:T{i}.mp3", 1)]);
            var db = ITunesDbChunkTree.Parse(File.ReadAllBytes(dbPath));
            ITunesDbWriter.AddTrack(db, new NewTrack { TrackId = i, IpodPath = $":iPod_Control:Music:F00:T{i}.mp3" });
            IPodTrackImporter.CommitDb(db, dbPath, _root, "Shuffle 1G", null);
        }

        Assert.True(IPodTrackImporter.DatabaseHasTracks(dbPath));
        Assert.Empty(Directory.GetFiles(ITunesDir, "*.orgzbak"));
    }

    [Fact]
    public void Backups_of_this_librarys_own_database_are_removed_and_an_iTunes_one_is_kept()
    {
        WriteRestoredPrefs();
        IPodSetup.PrepareIfNeeded(Device("Shuffle 1G"));
        var ours = Path.Combine(ITunesDir, "iTunesDB.orgzbak");
        File.Copy(Path.Combine(ITunesDir, "iTunesDB"), ours);
        File.WriteAllBytes(Path.Combine(ITunesDir, "iTunesSD.orgzbak"), new byte[576]);

        Assert.Equal(2, IPodSetup.RemoveOwnBackups(_root));
        Assert.Empty(Directory.GetFiles(ITunesDir, "*.orgzbak"));

        var itunes = ITunesDbWriter.CreateEmpty();
        File.WriteAllBytes(ours, ITunesDbChunkTree.Serialize(itunes));   // someone else's library ID
        File.WriteAllBytes(Path.Combine(ITunesDir, "iTunesSD.orgzbak"), new byte[576]);

        Assert.Equal(0, IPodSetup.RemoveOwnBackups(_root));
        Assert.Equal(2, Directory.GetFiles(ITunesDir, "*.orgzbak").Length);
    }

    [Fact]
    public void A_database_with_tracks_is_still_backed_up_before_its_first_rewrite()
    {
        ShuffleSdWriter.Write(ITunesDir, [new ShuffleSdTrack(":iPod_Control:Music:F00:ABCD.mp3", 1)]);
        ShuffleSdWriter.Write(ITunesDir, []);

        Assert.True(File.Exists(Path.Combine(ITunesDir, "iTunesSD.orgzbak")));
    }

    [Fact]
    public void A_set_up_iPod_is_left_alone()
    {
        var original = IPodSetup.BuildPrefs(Convert.FromHexString("0909090909090909"), new byte[8], new byte[8], "someone", "elsewhere");
        File.WriteAllBytes(Prefs, original);
        File.WriteAllBytes(Path.Combine(ITunesDir, "iTunesDB"), [1, 2, 3, 4]);
        ShuffleSdWriter.Write(ITunesDir, []);

        Assert.False(IPodSetup.PrepareIfNeeded(Device("Shuffle 1G")));
        Assert.Equal(original, File.ReadAllBytes(Prefs));
    }

    [Fact]
    public void Only_stock_iPods_are_set_up()
    {
        var device = new ConnectedDevice { MountPath = _root, DeviceType = DeviceType.RockboxIPod, Name = "RB" };
        Assert.False(IPodSetup.PrepareIfNeeded(device));
        Assert.False(File.Exists(Prefs));
    }
}
