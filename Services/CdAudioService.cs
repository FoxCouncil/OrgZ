// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Runtime.InteropServices;
using FoxRedbook;
using LibVLCSharp.Shared;
using Serilog;

namespace OrgZ.Services;

public class CdDiscInfo
{
    public string DrivePath { get; set; } = "";
    public int FirstTrack { get; set; }
    public int LastTrack { get; set; }
    public int[] TrackOffsets { get; set; } = [];
    public int LeadOutOffset { get; set; }
    public string? DiscId { get; set; }
    public string? TocString { get; set; }
    public string? ReleaseMbid { get; set; }
    public byte[]? CoverArtBytes { get; set; }
    public List<MediaItem> Tracks { get; set; } = [];
}

/// <summary>
/// Detects audio CDs in optical drives and reads the table of contents via
/// FoxRedbook's cross-platform SCSI passthrough.  Computes MusicBrainz DiscID and
/// enriches tracks with metadata from MusicBrainz + Cover Art Archive.
/// </summary>
public static class CdAudioService
{
    private static readonly ILogger _log = Logging.For("CdAudio");

#if WINDOWS
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr secAttr, uint creationDisposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint ioControlCode, IntPtr inBuffer, uint inBufferSize, IntPtr outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);

    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint IOCTL_STORAGE_CHECK_VERIFY = 0x002D4800;
#endif

    /// <summary>
    /// Checks if a specific CD-ROM drive has media inserted.
    /// Uses IOCTL_STORAGE_CHECK_VERIFY on Windows (instant, works for audio + data CDs).
    /// </summary>
    public static bool DriveHasMedia(DriveInfo drive)
    {
#if WINDOWS
        var devicePath = $@"\\.\{drive.Name.TrimEnd('\\')}";
        var handle = CreateFile(devicePath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            return false;
        }

        var hasMedia = DeviceIoControl(handle, IOCTL_STORAGE_CHECK_VERIFY, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        CloseHandle(handle);
        return hasMedia;
#else
        if (OperatingSystem.IsLinux())
        {
            // /sys/block/srN/size reports sectors visible on the device. Zero means
            // the tray is empty (or the disc isn't seated); non-zero means media is
            // present. Cheap, no privileged ioctl, no need to open /dev/srN.
            var name = Path.GetFileName(drive.Name.TrimEnd('/'));
            var sizePath = $"/sys/block/{name}/size";
            try
            {
                return File.Exists(sizePath)
                    && long.TryParse(File.ReadAllText(sizePath).Trim(), out var sectors)
                    && sectors > 0;
            }
            catch
            {
                return false;
            }
        }
        return drive.IsReady;
#endif
    }

    /// <summary>
    /// Returns all CD-ROM drives on the system (regardless of media state).
    /// </summary>
    public static List<DriveInfo> GetAllCdDrives()
    {
        if (OperatingSystem.IsLinux())
        {
            // DriveInfo.GetDrives on Linux enumerates mount points, not block
            // devices - and an audio CD has no filesystem to mount, so it never
            // shows up. Scan /dev/sr* directly; that's how the kernel exposes
            // optical drives. Synthetic DriveInfo objects work because the rest
            // of the pipeline only consumes .Name (passed to FoxRedbook).
            var drives = new List<DriveInfo>();
            try
            {
                foreach (var path in Directory.EnumerateFiles("/dev", "sr*"))
                {
                    var suffix = Path.GetFileName(path)[2..];
                    if (int.TryParse(suffix, out _))
                    {
                        drives.Add(new DriveInfo(path));
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Failed to enumerate /dev/sr* optical drives");
            }
            return drives;
        }

        return DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.CDRom)
            .ToList();
    }

    /// <summary>
    /// Returns only CD-ROM drives that currently have a disc inserted.
    /// </summary>
    public static List<DriveInfo> GetCdDrivesWithMedia()
    {
        return GetAllCdDrives().Where(DriveHasMedia).ToList();
    }

    /// <summary>
    /// Probes whether <paramref name="drive"/> can record audio CDs (MMC CD Mastering
    /// feature 0x002F), un-elevated, through the same SCSI passthrough used for TOC reads
    /// - GET CONFIGURATION is a read-class command, so no UAC is needed (only the actual
    /// WRITE at burn time is elevated).
    /// </summary>
    /// <remarks>
    /// Returns the drive's reported DAO capability when the probe runs. Returns
    /// <c>true</c> (optimistic) when the drive can't be opened for probing - e.g. a
    /// mounted data disc blocks the un-elevated write-access handle - so we never hide a
    /// real recorder; the burn itself re-checks <c>SupportsDaoBurn</c> and fails cleanly
    /// on a true reader. Only a positive "no DAO" answer returns <c>false</c>.
    /// </remarks>
    public static bool IsAudioBurner(DriveInfo drive)
    {
        ArgumentNullException.ThrowIfNull(drive);

        var drivePath = drive.Name.TrimEnd('\\', '/');
        var openPath = OperatingSystem.IsMacOS() ? ResolveMacBsdDevice(drivePath) ?? drivePath : drivePath;

        try
        {
            using var optical = OpticalDrive.Open(openPath);
            if (optical is not IScsiTransport transport)
            {
                _log.Debug("Burner probe: {Drive} exposes no IScsiTransport; assuming writable", drivePath);
                return true;
            }

            var supports = new FoxOrangebook.BurnSession(transport).SupportsDaoBurn();
            _log.Information("Burner probe: {Drive} ({Vendor} {Product}) DAO audio burn = {Supports}", drivePath, optical.Inquiry.Vendor, optical.Inquiry.Product, supports);
            return supports;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Burner probe could not open {Drive}; assuming writable", drivePath);
            return true;
        }
    }

    /// <summary>
    /// The identity of the audio disc in a drive, or null when the disc has no audio track.
    ///
    /// The table of contents is read first. The library's full read computes the disc's
    /// MusicBrainz id, and it throws for a disc with no audio track: a data disc left in the
    /// drive was then reported as a failed read, with a warning each time the drive was looked at.
    /// </summary>
    internal static DiscInfo? ReadAudioDisc(IOpticalDrive optical)
    {
        var toc = optical.ReadTocAsync().GetAwaiter().GetResult();
        if (!toc.Tracks.Any(t => t.Type == FoxRedbook.TrackType.Audio))
        {
            return null;
        }

        return optical.ReadDiscInfoAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Reads the TOC from an audio CD via FoxRedbook (cross-platform SCSI passthrough).
    /// Builds cdda:// URIs for LibVLC playback and enriches via MusicBrainz + Cover Art Archive.
    ///
    /// <paramref name="chooseRelease"/> answers the MusicBrainz multi-release case: given every
    /// candidate pressing, it returns the one this physical disc is. Null, or a null answer,
    /// takes the first.
    /// </summary>
    public static async Task<CdDiscInfo> ReadDiscAsync(LibVLC vlc, DriveInfo drive, Func<IReadOnlyList<DiscLookupResult>, Task<DiscLookupResult?>>? chooseRelease = null)
    {
        var drivePath = drive.Name.TrimEnd('\\', '/');

        string volumeLabel;
        try
        {
            volumeLabel = drive.VolumeLabel;
        }
        catch
        {
            volumeLabel = "";
        }

        var info = new CdDiscInfo { DrivePath = drivePath };

        // FoxRedbook wants a bare BSD name (disk4) or /dev/ path on macOS; .NET hands us
        // the mount point (/Volumes/Audio CD). Resolve mount → device before opening.
        var openPath = OperatingSystem.IsMacOS() ? ResolveMacBsdDevice(drivePath) ?? drivePath : drivePath;

        // MacOpticalDrive ctor runs DA + IOKit work that doesn't belong on the
        // UI thread (it shells diskutil, walks the IOKit tree, claims exclusive
        // SCSI access). Run it on the thread pool.
        //
        // macOS dev note: SCSITaskUserClient access is gated on the calling
        // binary's code signature. The .NET-generated apphost (`bin/.../OrgZ`)
        // is ad-hoc signed and gets kIOReturnUnsupported. Launch via
        // `scripts/run-mac.sh` (which uses `dotnet exec OrgZ.dll`) so the host
        // process is Microsoft-signed `dotnet` and the kernel grants access.
        // Once Developer ID signing is wired into Velopack pack this becomes
        // a non-issue for released builds.
        DiscInfo? discInfo;
        ushort profile = 0;
        try
        {
            (discInfo, profile) = await Task.Run<(DiscInfo?, ushort)>(() =>
            {
                using var optical = OpticalDrive.Open(openPath);
                var d = ReadAudioDisc(optical);
                if (d is null)
                {
                    return (null, (ushort)0);
                }

                // Media profile distinguishes burned discs (CD-R 0x09 / CD-RW 0x0A)
                // from pressed CD-ROMs. Read-class probe; failure just leaves 0.
                ushort p = 0;
                if (optical is IScsiTransport transport)
                {
                    try
                    {
                        p = new FoxOrangebook.DataBurnSession(transport).GetCurrentProfile();
                    }
                    catch
                    {
                        // Treated as pressed media.
                    }
                }

                return (d, p);
            });
        }
        catch (OpticalDriveException ex) when (ex.Message.Contains("ASC 0x24", StringComparison.Ordinal))
        {
            // READ TOC answered 5/24/00 (INVALID FIELD IN CDB): there's no TOC to read.
            // Routine for a blank disc (e.g. right after an erase), not a drive fault.
            _log.Debug("No readable TOC in {DrivePath} - blank disc", drivePath);
            return info;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "FoxRedbook ReadDiscInfo failed for {DrivePath} (open={OpenPath})", drivePath, openPath);
            return info;
        }

        if (discInfo is null)
        {
            // A data disc (a DVD, a software CD). Not a fault and not an audio CD.
            _log.Debug("No audio tracks on disc in {DrivePath}", drivePath);
            return info;
        }

        var toc = discInfo.Toc;
        var audioTracks = toc.Tracks.Where(t => t.Type == FoxRedbook.TrackType.Audio).ToList();
        if (audioTracks.Count == 0)
        {
            _log.Debug("No audio tracks on disc in {DrivePath}", drivePath);
            return info;
        }

        info.FirstTrack = audioTracks[0].Number;
        info.LastTrack = audioTracks[^1].Number;
        info.TrackOffsets = audioTracks.Select(t => (int)t.StartLba).ToArray();
        info.LeadOutOffset = (int)toc.LeadOutLba;
        info.DiscId = discInfo.MusicBrainzDiscId;
        info.TocString = DiscIdService.BuildTocString(info.FirstTrack, info.LastTrack, info.TrackOffsets, info.LeadOutOffset);
        _log.Debug("DiscID computed: {DiscId} for {DrivePath}", info.DiscId, info.DrivePath);

        var label = string.IsNullOrWhiteSpace(volumeLabel) ? "Audio CD" : volumeLabel;

        foreach (var track in audioTracks)
        {
            var duration = TimeSpan.FromSeconds(track.SectorCount / 75.0);
            // On macOS libvlc's cdda:// access module asserts inside CoreFoundation
            // and kills the host process. cddafs exposes each CDDA track as a
            // synthetic AIFF file at the mount point, which libvlc plays cleanly.
            // Until we move playback to FoxRedbook streaming, route through the
            // AIFF on macOS only; Windows/Linux keep using libvlc's cdda module.
            // libvlc CDDA MRL is `cdda://<device>`. On Windows drivePath is `D:`
            // (no leading slash), so `cdda:///D:/` parses to authority="" path="/D:/".
            // On Linux drivePath is `/dev/sr0`; appending it after `cdda://` keeps the
            // single leading slash and yields `cdda:///dev/sr0` (path="/dev/sr0").
            // The old `cdda:///{drivePath}/` form double-slashed Linux paths into
            // `cdda:////dev/sr0/`, which libvlc rejects with "input can't be opened".
            string streamUrl;
            if (OperatingSystem.IsMacOS())
            {
                streamUrl = new Uri(Path.Combine(drivePath, $"{track.Number} Audio Track.aiff")).AbsoluteUri;
            }
            else if (OperatingSystem.IsLinux())
            {
                streamUrl = $"cdda://{drivePath}";
            }
            else
            {
                streamUrl = $"cdda:///{drivePath}/";
            }
            info.Tracks.Add(new MediaItem
            {
                Id = $"cd:{drivePath}:{track.Number}",
                Kind = MediaKind.Music,
                Title = $"Track {track.Number}",
                Album = label,
                Track = (uint)track.Number,
                Duration = duration,
                StreamUrl = streamUrl,
                Source = "cdda",
            });
        }

        // A disc that carries its own CD-TEXT names itself - apply it as the baseline
        // (pressed discs can still get MusicBrainz enrichment over it below).
        if (discInfo.CdText is { } cdText)
        {
            if (!string.IsNullOrWhiteSpace(cdText.AlbumTitle))
            {
                label = cdText.AlbumTitle;
            }

            foreach (var item in info.Tracks)
            {
                var tt = cdText.Tracks.FirstOrDefault(t => item.Track is { } n && t.Number == (int)n);
                item.Album = label;
                if (!string.IsNullOrWhiteSpace(tt?.Title))
                {
                    item.Title = tt.Title;
                }

                var performer = !string.IsNullOrWhiteSpace(tt?.Performer) ? tt.Performer : cdText.AlbumPerformer;
                if (!string.IsNullOrWhiteSpace(performer))
                {
                    item.Artist = performer;
                }

                if (string.IsNullOrWhiteSpace(item.Genre) && !string.IsNullOrWhiteSpace(cdText.Genre))
                {
                    item.Genre = cdText.Genre;
                }
            }

            _log.Information("CD-TEXT read from {Drive}: “{Album}”, {TrackCount} titled track(s)", drivePath, label, cdText.Tracks.Count);
        }

        // Recordable media (CD-R / CD-RW) is a home-burned disc: its CD-TEXT - or the
        // lack of it - is the truth. Never dress it in a pressed release's metadata.
        if (profile is CdBurnService.ProfileCdR or CdBurnService.ProfileCdRw)
        {
            _log.Information("Recordable disc ({Media}) in {Drive}: CD-TEXT only, skipping MusicBrainz", CdBurnService.MediaLabelForProfile(profile), drivePath);
            return info;
        }

        await EnrichFromMusicBrainzAsync(info, chooseRelease);

        return info;
    }

    private static async Task EnrichFromMusicBrainzAsync(CdDiscInfo info, Func<IReadOnlyList<DiscLookupResult>, Task<DiscLookupResult?>>? chooseRelease)
    {
        if (string.IsNullOrEmpty(info.DiscId))
        {
            return;
        }

        var cached = CdMetadataStore.GetCdMetadata(info.DiscId);
        // Re-fetch only when the row predates the current lookup pipeline. The old rule
        // ("missing art or genre → refetch") re-ran the full MB+CAA round trip - with its
        // 1.1s rate-limit stalls - on EVERY insertion of a disc that genuinely has no
        // cover in the archive. A row saved at the current version is the settled answer,
        // art or no art.
        bool needsRefetch = cached != null && cached.LookupVersion < CachedCdMetadata.CurrentLookupVersion;
        if (cached != null && !needsRefetch)
        {
            ApplyCachedMetadata(info, cached);
            return;
        }
        if (cached != null)
        {
            _log.Information("Cached CD metadata for disc {DiscId} is lookup-version {Version} (current {Current}) — re-running MusicBrainz", info.DiscId, cached.LookupVersion, CachedCdMetadata.CurrentLookupVersion);
        }

        var candidates = await MusicBrainzService.LookupReleasesByDiscIdAsync(info.DiscId);
        if (candidates.Count == 0 && !string.IsNullOrEmpty(info.TocString))
        {
            candidates = await MusicBrainzService.LookupReleasesByTocAsync(info.TocString);
        }

        if (candidates.Count == 0)
        {
            return;
        }

        // Multiple pressings match this disc: ask which one it is (a cancelled picker
        // takes the first, the old behavior). The choice is cached, so it's asked once.
        var result = candidates.Count > 1 && chooseRelease is { } choose
            ? await choose(candidates) ?? candidates[0]
            : candidates[0];

        _log.Information("MusicBrainz match ({Count} candidate(s)): Artist={Artist} Title={Title} Year={Year}", candidates.Count, result.Artist, result.Title, result.Year);
        info.ReleaseMbid = result.ReleaseMbid;

        byte[]? coverArt = null;
        if (!string.IsNullOrEmpty(result.ReleaseMbid))
        {
            coverArt = await MusicBrainzService.FetchCoverArtAsync(result.ReleaseMbid, result.ReleaseGroupMbid);
        }

        var tracksJson = System.Text.Json.JsonSerializer.Serialize(result.Tracks);
        CdMetadataStore.SaveCdMetadata(new CachedCdMetadata
        {
            DiscId = info.DiscId,
            ReleaseMbid = result.ReleaseMbid,
            Artist = result.Artist,
            Album = result.Title,
            Year = result.Year,
            Genre = result.Genre,
            TracksJson = tracksJson,
            CoverArt = coverArt,
            LookupVersion = CachedCdMetadata.CurrentLookupVersion,
        });

        ApplyLookupResult(info, result, coverArt);
    }

    private static void ApplyCachedMetadata(CdDiscInfo info, CachedCdMetadata cached)
    {
        info.ReleaseMbid = cached.ReleaseMbid;
        info.CoverArtBytes = cached.CoverArt;

        if (string.IsNullOrEmpty(cached.Album))
        {
            return;
        }

        List<TrackInfo>? trackInfos = null;
        if (!string.IsNullOrEmpty(cached.TracksJson))
        {
            trackInfos = System.Text.Json.JsonSerializer.Deserialize<List<TrackInfo>>(cached.TracksJson);
        }

        foreach (var track in info.Tracks)
        {
            // Album is the clean title only - the year lives in track.Year (and the
            // grid's Year column), not appended to the album name/tag/folder.
            track.Album = cached.Album;
            track.Artist = cached.Artist;
            track.Genre = cached.Genre;
            if (cached.Year.HasValue)
            {
                track.Year = cached.Year;
            }

            var mbTrack = trackInfos?.FirstOrDefault(t => t.Position == track.Track);
            if (mbTrack != null)
            {
                track.Title = mbTrack.Title;
                if (!string.IsNullOrWhiteSpace(mbTrack.Artist))
                {
                    track.Artist = mbTrack.Artist;
                }
            }
        }
    }

    private static void ApplyLookupResult(CdDiscInfo info, DiscLookupResult result, byte[]? coverArt)
    {
        info.CoverArtBytes = coverArt;

        foreach (var track in info.Tracks)
        {
            // Album is the clean title only - the year lives in track.Year, not the name.
            track.Album = result.Title;
            track.Artist = result.Artist;
            track.Genre = result.Genre;
            if (result.Year.HasValue)
            {
                track.Year = result.Year;
            }

            var mbTrack = result.Tracks.FirstOrDefault(t => t.Position == track.Track);
            if (mbTrack != null)
            {
                track.Title = mbTrack.Title;
                if (!string.IsNullOrWhiteSpace(mbTrack.Artist))
                {
                    track.Artist = mbTrack.Artist;
                }
            }
        }
    }

    // Translates a macOS mount point like "/Volumes/Audio CD" to the underlying BSD device
    // ("/dev/disk4") by parsing `df -P` output. FoxRedbook's IOKit lookup needs the device,
    // not the mount path. Shelling out keeps us off the moving target of statfs struct
    // layouts across macOS ABIs; a single fork on disc-insert is fine.
    internal static string? ResolveMacBsdDevice(string mountPath)
    {
        try
        {
            var df = Helpers.ToolProcess.Run("/bin/df", ["-P", mountPath], TimeSpan.FromSeconds(2));
            if (!df.Started || df.TimedOut)
            {
                return null;
            }

            var output = df.Output;

            // POSIX df output: header line, then "<filesystem> <blocks> <used> ... <mount>".
            // First whitespace-separated token on line 2 is the device path.
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 2)
            {
                return null;
            }

            var firstToken = lines[1].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return string.IsNullOrEmpty(firstToken) || !firstToken.StartsWith("/dev/", StringComparison.Ordinal)
                ? null
                : firstToken;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "df failed to resolve BSD device for {MountPath}", mountPath);
            return null;
        }
    }
}
