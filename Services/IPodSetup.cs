// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Security.Cryptography;
using System.Text;

namespace OrgZ.Services;

/// <summary>
/// Whether a stock iPod has been set up, and setting it up.
///
/// A new or freshly restored iPod carries a 36-byte, nearly empty <c>iPod_Control/iTunes/iTunesPrefs</c>.
/// That is what makes iTunes show "Welcome to Your New iPod". Clicking Continue replaces it with a
/// 1,232-byte record that starts <c>frpd</c> and names the library that owns the iPod, and writes an empty
/// <c>iTunesDB</c>, an empty <c>iTunesSD</c> (on a Shuffle) and <c>iTunesPrefs.plist</c> beside it
/// (captured 2026-09-12 by snapshotting a restored Shuffle 1G on both sides of that click, iTunes 12.13.10).
/// Until then iTunes treats the drive as its own: it mounts it to copy tracks and ejects it again when done.
///
/// When OrgZ adopts an iPod that has not been set up, it does the setup itself - the iPod belongs to this
/// OrgZ library, with disk use enabled, and ready to sync.
/// </summary>
public static class IPodSetup
{
    private static readonly Serilog.ILogger _log = Logging.For("IPodSetup");

    private static readonly byte[] PrefsMagic = "frpd"u8.ToArray();
    private const int PrefsLength = 1232;
    private const int DiskUseOffset = 0x1F;

    /// <summary>Where the owning library's 8-byte id sits in the prefs record (iTunes writes it twice).</summary>
    private static readonly int[] LibraryIdOffsets = [0x0C, 0x60];

    /// <summary>Two further 8-byte ids iTunes writes per computer; OrgZ keeps one stable pair per install.</summary>
    private const int ComputerIdOffset = 0x14;
    private const int HostIdOffset = 0x50;

    /// <summary>Owner names, each written twice as iTunes does: user name, then computer name.</summary>
    private static readonly int[] UserNameOffsets = [0x180, 0x240];
    private static readonly int[] ComputerNameOffsets = [0x1C0, 0x280];
    private const int NameSlotLength = 0x40;

    /// <summary>
    /// The rest of the record exactly as iTunes wrote it, with every id and name removed: offsets and the
    /// non-zero bytes found there. Everything else is zero.
    /// </summary>
    private static readonly (int Offset, string Hex)[] PrefsTemplate =
    [
        (0x000, "667270640100190001010001"),
        (0x023, "01"),
        (0x035, "02"),
        (0x04B, "0101"),
        (0x059, "010104"),
        (0x068, "02"),
        (0x07A, "01"),
        (0x084, "04"),
        (0x099, "01"),
        (0x09E, "01"),
        (0x0A9, "010001"),
        (0x0F4, "ff"),
        (0x10F, "01"),
        (0x117, "0f"),
        (0x11C, "01010001"),
        (0x124, "010180"),
    ];

    /// <summary>What iTunes stamps as its version in the plist; kept so iTunes reads the file as its own.</summary>
    private const string ITunesVersion = "12.13.10";

    /// <summary>True when the iPod has been set up by iTunes or by OrgZ: its prefs file is a full <c>frpd</c> record.</summary>
    public static bool IsSetUp(string mountPath)
    {
        try
        {
            var path = IPodHostPrefs.PrefsPath(mountPath);
            if (!File.Exists(path))
            {
                return false;
            }

            using var stream = File.OpenRead(path);
            if (stream.Length < 0x40)
            {
                return false;
            }
            Span<byte> head = stackalloc byte[4];
            stream.ReadExactly(head);
            return head.SequenceEqual(PrefsMagic);
        }
        catch
        {
            return true;   // unreadable is not proof of new; never set up over a device we can't read
        }
    }

    /// <summary>
    /// Sets up an iPod that has not been set up. Writes nothing when it already has been. Returns true when
    /// setup ran.
    /// </summary>
    public static bool PrepareIfNeeded(ConnectedDevice device)
    {
        if (device.DeviceType != DeviceType.StockIPod)
        {
            return false;
        }

        // Setup writes the device's database. It takes its turn with every other device write.
        return DeviceWriteGate.Run(device.MountPath, () => PrepareStockIPod(device));
    }

    private static bool PrepareStockIPod(ConnectedDevice device)
    {
        if (IsSetUp(device.MountPath))
        {
            return CompleteIfUnfinished(device);
        }

        try
        {
            var iTunesDir = IPodPaths.ITunesDir(device.MountPath);
            WriteSkeleton(device.MountPath);

            var libraryId = PersistentId("OrgZ.iPod.LibraryId");
            var prefs = BuildPrefs(libraryId, PersistentId("OrgZ.iPod.ComputerId"), PersistentId("OrgZ.iPod.HostId"), Environment.UserName, Environment.MachineName);

            // The database first: if it can't be written, the iPod is left looking new rather than
            // claimed with nothing behind the claim.
            WriteEmptyDatabase(device, libraryId);

            var prefsPath = IPodHostPrefs.PrefsPath(device.MountPath);
            AtomicFile.WriteAllBytes(prefsPath, prefs);   // only ever replaces the blank a restore leaves, which holds nothing worth a backup
            AtomicFile.WriteAllBytes(Path.Combine(iTunesDir, "iTunesPrefs.plist"), Encoding.UTF8.GetBytes(BuildPlist(prefs)));

            _log.Information("Set up {Name} at {Mount}: owned by this OrgZ library, disk use enabled", device.Name, device.MountPath);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not set up the iPod at {Mount}", device.MountPath);
            return false;
        }
    }

    /// <summary>
    /// A set-up iPod whose database never got written - setup interrupted, by iTunes or by a crash - can't be
    /// synced and plays nothing. Writes the missing empty database (and track list, on a Shuffle), stamped with
    /// the owner the prefs already name. Leaves it alone while iTunes holds its lock file, since iTunes is
    /// part-way through writing that very database.
    /// </summary>
    private static bool CompleteIfUnfinished(ConnectedDevice device)
    {
        if (string.IsNullOrWhiteSpace(device.IpodGeneration)
            || IPodCapabilities.ChecksumFor(device.IpodGeneration) is not (IPodChecksum.None or IPodChecksum.Hash58 or IPodChecksum.ITunesSD))
        {
            return false;
        }

        var iTunesDir = IPodPaths.ITunesDir(device.MountPath);
        var dbPath = IPodPaths.ITunesDb(device.MountPath);
        bool dbMissing = !File.Exists(dbPath) || new FileInfo(dbPath).Length == 0;
        bool sdMissing = IPodCapabilities.ChecksumFor(device.IpodGeneration) == IPodChecksum.ITunesSD && !File.Exists(Path.Combine(iTunesDir, "iTunesSD"));
        if ((!dbMissing && !sdMissing) || File.Exists(Path.Combine(iTunesDir, "iTunesLock")))
        {
            return false;
        }

        try
        {
            var prefs = File.ReadAllBytes(IPodHostPrefs.PrefsPath(device.MountPath));
            WriteSkeleton(device.MountPath);
            WriteEmptyDatabase(device, prefs.AsSpan(LibraryIdOffsets[0], 8));
            _log.Information("Finished setting up {Name} at {Mount}: it was set up but had no database", device.Name, device.MountPath);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not finish setting up the iPod at {Mount}", device.MountPath);
            return false;
        }
    }

    /// <summary>
    /// The folders and placeholder iTunes lays down on a restored iPod, so a volume OrgZ sets up from blank
    /// looks the same as one iTunes did: <c>iPod_Control/iTunes</c>, <c>Music/F00</c>-<c>F49</c>, and a
    /// 384 KiB zero-filled <c>iTunesControl</c> (present on every restored iPod examined, contents always zero;
    /// its purpose isn't documented, so it is reproduced exactly rather than guessed at). Existing items are
    /// left untouched.
    /// </summary>
    internal static void WriteSkeleton(string mountPath)
    {
        var iTunesDir = IPodPaths.ITunesDir(mountPath);
        Directory.CreateDirectory(iTunesDir);

        var music = Path.Combine(mountPath, "iPod_Control", "Music");
        for (int i = 0; i < IPodTrackImporter.MusicFolderCount; i++)
        {
            Directory.CreateDirectory(Path.Combine(music, $"F{i:00}"));
        }

        var control = Path.Combine(iTunesDir, "iTunesControl");
        if (!File.Exists(control))
        {
            using var stream = new FileStream(control, FileMode.CreateNew, FileAccess.Write);
            stream.SetLength(ITunesControlLength);
        }
    }

    private const long ITunesControlLength = 384 * 1024;

    /// <summary>The prefs record: the template, this library's ids, the owner names, and disk use on.</summary>
    internal static byte[] BuildPrefs(ReadOnlySpan<byte> libraryId, ReadOnlySpan<byte> computerId, ReadOnlySpan<byte> hostId, string userName, string computerName)
    {
        var bytes = new byte[PrefsLength];
        foreach (var (offset, hex) in PrefsTemplate)
        {
            Convert.FromHexString(hex).CopyTo(bytes, offset);
        }

        foreach (var offset in LibraryIdOffsets)
        {
            libraryId[..8].CopyTo(bytes.AsSpan(offset));
        }
        computerId[..8].CopyTo(bytes.AsSpan(ComputerIdOffset));
        hostId[..8].CopyTo(bytes.AsSpan(HostIdOffset));

        foreach (var offset in UserNameOffsets)
        {
            WriteName(bytes, offset, userName);
        }
        foreach (var offset in ComputerNameOffsets)
        {
            WriteName(bytes, offset, computerName.ToUpperInvariant());
        }

        bytes[DiskUseOffset] = 1;
        return bytes;
    }

    /// <summary>The plist iTunes writes beside the prefs: empty id lists, the prefs record, the iTunes version.</summary>
    internal static string BuildPlist(byte[] prefs)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        sb.Append("<plist version=\"1.0\">\n<dict>\n");
        foreach (var key in new[] { "AudiobookPlaylistIDs", "AudiobookTrackIDs", "MusicAlbumIDs", "MusicArtistIDs", "MusicGenreNames", "MusicPlaylistIDs", "MusicTrackIDs", "PodcastChannelIDs", "PodcastPlaylistIDs", "PodcastTrackIDs" })
        {
            sb.Append("\t<key>").Append(key).Append("</key>\n\t<array/>\n");
        }
        sb.Append("\t<key>iPodPrefs</key>\n\t<data>\n");
        var b64 = Convert.ToBase64String(prefs);
        for (int i = 0; i < b64.Length; i += 68)
        {
            sb.Append('\t').Append(b64, i, Math.Min(68, b64.Length - i)).Append('\n');
        }
        sb.Append("\t</data>\n");
        sb.Append("\t<key>iTunesVersion</key>\n\t<string>").Append(ITunesVersion).Append("</string>\n");
        sb.Append("</dict>\n</plist>\n");
        return sb.ToString();
    }

    /// <summary>
    /// An empty database the firmware and iTunes both accept, stamped with the owning library's id. Only on
    /// tiers OrgZ writes the binary iTunesDB for, and only when there is none - an existing database is the
    /// iPod's content and is never replaced here.
    /// </summary>
    private static void WriteEmptyDatabase(ConnectedDevice device, ReadOnlySpan<byte> libraryId)
    {
        if (string.IsNullOrWhiteSpace(device.IpodGeneration))
        {
            // Without the model, the database format is a guess - and a wrong one leaves an iPod the
            // firmware can't read. Refuse, so the iPod stays looking new until it's identified.
            throw new InvalidOperationException("The iPod's model isn't known yet, so its database format isn't either.");
        }

        var checksum = IPodCapabilities.ChecksumFor(device.IpodGeneration);
        if (checksum is not (IPodChecksum.None or IPodChecksum.Hash58 or IPodChecksum.ITunesSD))
        {
            return;   // the Nano 5G's SQLite library and the hashAB tiers are not created from scratch
        }

        var dbPath = IPodPaths.ITunesDb(device.MountPath);
        if (!File.Exists(dbPath) || new FileInfo(dbPath).Length == 0)
        {
            if (checksum == IPodChecksum.Hash58 && string.IsNullOrWhiteSpace(device.FireWireGuid))
            {
                throw new InvalidOperationException("This iPod needs its FireWire GUID to sign a database, and it isn't known yet.");
            }

            ITunesDbDocument doc;
            if (checksum == IPodChecksum.ITunesSD)
            {
                doc = ITunesDbChunkTree.Parse(BuildITunesEmptyDatabase(libraryId, DateTime.UtcNow));
            }
            else
            {
                doc = ITunesDbWriter.CreateEmpty();
                libraryId[..8].CopyTo(doc.Root.Header.AsSpan(0x18));
                libraryId[..8].CopyTo(doc.Root.Header.AsSpan(OwnerOffset));
            }
            if (!string.IsNullOrWhiteSpace(device.Name))
            {
                ITunesDbWriter.RenameMasterPlaylists(doc, device.Name);
            }
            IPodTrackImporter.CommitDb(doc, dbPath, device.MountPath, device.IpodGeneration, device.FireWireGuid);
        }

        if (checksum == IPodChecksum.ITunesSD && !File.Exists(Path.Combine(IPodPaths.ITunesDir(device.MountPath), "iTunesSD")))
        {
            ShuffleSdWriter.Write(IPodPaths.ITunesDir(device.MountPath), []);
        }
    }

    /// <summary>Where an iTunesDB names the library that owns it (iTunes' <c>id_0x24</c>; the same 8 bytes as <c>iTunesPrefs</c> 0x0C).</summary>
    internal const int OwnerOffset = 0x24;

    /// <summary>
    /// The empty iTunesDB iTunes 12.13 writes when it sets up an iPod Shuffle, captured off a Shuffle 1G, with its
    /// identifiers and times zeroed and the master playlist renamed "iPod". Version 0x73, five data sets: albums,
    /// tracks, podcast playlists, playlists (both holding the master playlist) and the library's sync id. OrgZ's own
    /// minimal database had two data sets and no playlists set, and a Shuffle set up with it and synced blinked
    /// orange; one synced on top of iTunes' played.
    /// </summary>
    private const string ITunesEmptyDatabaseTemplate = "H4sIAAAAAAAC/8vNSEr5wsDAwMPHwMAIpIuBmJUBAZgYkpkYCILUPAYagf9AIMnARVUzczOKUxKA9B4gZqGBm3MzchJjaBQeyG5npI3bS2jt9gnABMZMG7cXxNAsXCoLdgDpKywIt2Ozh5FG9pPv7vwUCSBtgOYuEJsDSSyTIYAhnyEFrr4DmOtT8JrMCNbLCec5o8jaMYij8JkYdFCChZchAkWehWE3Cp8Zjc/BUIHCd2fQRPGPCND+wRTuIw1colG6TQFGahpaumWgUh6jtOyvGOJxhlweM9HE/NHyeLQ8HgWj5fFoeUxKedyAlI+pCQwIAACyMBvVDA4AAA==";

    /// <summary>iTunes' empty Shuffle database, filled in for this library: owner, database and playlist ids, times, time zone.</summary>
    internal static byte[] BuildITunesEmptyDatabase(ReadOnlySpan<byte> libraryId, DateTime utcNow)
    {
        byte[] db;
        using (var gz = new System.IO.Compression.GZipStream(new MemoryStream(Convert.FromBase64String(ITunesEmptyDatabaseTemplate)), System.IO.Compression.CompressionMode.Decompress))
        using (var ms = new MemoryStream())
        {
            gz.CopyTo(ms);
            db = ms.ToArray();
        }

        RandomNumberGenerator.Fill(db.AsSpan(0x18, 8));                     // this database's own id
        libraryId[..8].CopyTo(db.AsSpan(OwnerOffset));                        // the owning library
        PersistentId("OrgZ.iPod.DatabaseLibraryId").CopyTo(db.AsSpan(0x48)); // the library's persistent id
        BitConverter.TryWriteBytes(db.AsSpan(0x6C), (int)TimeZoneInfo.Local.GetUtcOffset(utcNow).TotalSeconds);

        uint macNow = (uint)(utcNow - new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        var playlistId = RandomNumberGenerator.GetBytes(8);
        int headerSize = BitConverter.ToInt32(db, 4);
        for (int off = headerSize; off + 16 <= db.Length;)
        {
            int total = BitConverter.ToInt32(db, off + 8);
            int type = BitConverter.ToInt32(db, off + 12);
            if (type is 2 or 3)
            {
                int mhyp = off + 96 + 92;   // past the data set and playlist-list headers
                BitConverter.TryWriteBytes(db.AsSpan(mhyp + 0x18), macNow);   // created
                playlistId.CopyTo(db.AsSpan(mhyp + 0x1C));                     // the master playlist is one playlist in both sets
                BitConverter.TryWriteBytes(db.AsSpan(mhyp + 0x58), macNow);   // modified
            }
            else if (type == 9)
            {
                Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()).CopyTo(db, off + 96);
            }
            off += total;
        }
        return db;
    }

    private static void WriteName(byte[] bytes, int offset, string name)
    {
        var utf8 = Encoding.UTF8.GetBytes(name);
        Array.Copy(utf8, 0, bytes, offset, Math.Min(utf8.Length, NameSlotLength - 1));
    }

    /// <summary>
    /// Whether the iPod's database (in <paramref name="iTunesDir"/>) names this OrgZ library as its owner - it was
    /// set up here. What OrgZ made itself holds nothing worth a backup; one that came from iTunes does.
    /// </summary>
    internal static bool IsOwnedByThisLibrary(string iTunesDir) => IsOwnedByThisLibrary(iTunesDir, "iTunesDB");

    /// <summary>
    /// Deletes database backups that only ever held what this OrgZ library put on the iPod. Builds before the
    /// ownership check backed those up on the second write of a sync, leaving copies behind after every erase.
    /// A backup of an iTunes library is kept.
    /// </summary>
    public static int RemoveOwnBackups(string mountPath)
    {
        var dir = IPodPaths.ITunesDir(mountPath);
        if (!IsOwnedByThisLibrary(dir, "iTunesDB.orgzbak"))
        {
            return 0;
        }

        int removed = 0;
        foreach (var name in new[] { "iTunesDB.orgzbak", "iTunesSD.orgzbak" })
        {
            var path = Path.Combine(dir, name);
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    removed++;
                }
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Could not remove {Path}", path);
            }
        }
        if (removed > 0)
        {
            _log.Information("Removed {Count} backup(s) of this library's own database from {Mount}", removed, mountPath);
        }
        return removed;
    }

    private static bool IsOwnedByThisLibrary(string iTunesDir, string fileName)
    {
        if (Settings.Get<string?>("OrgZ.iPod.LibraryId", null) is not { Length: 16 } hex)
        {
            return false;
        }
        try
        {
            var header = new byte[0x2C];
            using (var fs = File.OpenRead(Path.Combine(iTunesDir, fileName)))
            {
                if (fs.Read(header, 0, header.Length) < header.Length || !header.AsSpan(0, 4).SequenceEqual("mhbd"u8))
                {
                    return false;
                }
            }
            // Where iTunes keeps the owner; databases set up by earlier OrgZ builds carried it at 0x18.
            var id = Convert.FromHexString(hex);
            return header.AsSpan(OwnerOffset, 8).SequenceEqual(id) || header.AsSpan(0x18, 8).SequenceEqual(id);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>An 8-byte id stored in settings, made once per install and reused for every iPod after.</summary>
    private static byte[] PersistentId(string key)
    {
        var hex = Settings.Get<string?>(key, null);
        if (hex is { Length: 16 })
        {
            try
            {
                return Convert.FromHexString(hex);
            }
            catch (FormatException)
            {
                // regenerate below
            }
        }

        var id = RandomNumberGenerator.GetBytes(8);
        Settings.Set(key, Convert.ToHexString(id));
        Settings.Save();
        return id;
    }
}
