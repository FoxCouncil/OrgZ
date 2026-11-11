// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using Serilog;

namespace OrgZ.Services;

/// <summary>Result of importing one track onto a device.</summary>
public sealed record IPodImportResult(uint TrackId, string IpodPath, string DestFile, string? Title, ulong Dbid);

/// <summary>
/// Copies a library track onto a stock iPod and registers it in the iTunesDB.
/// Formats the iPod can play (MP3/AAC/ALAC/AIFF/WAV) are copied as-is; anything
/// else (FLAC) is transcoded to ALAC (.m4a, lossless) via ffmpeg. The file lands
/// in iPod_Control/Music/F00 and the DB is updated through <see cref="ITunesDbWriter"/>
/// with a backup + atomic replace + re-parse check.
/// </summary>
public static class IPodTrackImporter
{
    private static readonly ILogger _log = Logging.For("IPodImport");

    // Containers/codecs a stock iPod (5G/5.5G era) plays without transcoding.
    private static readonly HashSet<string> CompatibleExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".m4a", ".m4b", ".aac", ".aif", ".aiff", ".wav" };

    /// <summary>True when a stock iPod plays this file extension as-is (no transcode needed).</summary>
    internal static bool IsNativelyCompatible(string extension) => CompatibleExtensions.Contains(extension);

    /// <summary>
    /// Container we produce on disk: the source extension (lower-cased) when natively
    /// playable, otherwise ALAC in an .m4a wrapper.
    /// </summary>
    internal static string TargetExtension(string sourceExtension)
        => IsNativelyCompatible(sourceExtension) ? sourceExtension.ToLowerInvariant() : ".m4a";

    /// <summary>True when the file's audio codec is ALAC (regardless of extension - it hides in the same
    /// .m4a container as AAC). The devices that can't decode ALAC (iPod 1G/2G, Shuffle 1G/2G) need this
    /// container-level check; unreadable files read as "not ALAC" so they fall back to a plain copy.</summary>
    internal static bool IsAlacFile(string sourceFile)
    {
        try
        {
            using var f = TagLib.File.Create(sourceFile);
            return f.Properties.Codecs?.OfType<TagLib.IAudioCodec>().Any(c => c.Description?.Contains("alac", StringComparison.OrdinalIgnoreCase) == true) == true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Stock iPods (5G/5.5G) decode ALAC only up to 48 kHz / 16-bit, and the iTunesDB stores
    /// the sample rate as <c>rate &lt;&lt; 16</c> (so anything &gt; 65535 corrupts). Keep a
    /// source rate already &lt;= 48 kHz, otherwise resample to CD 44.1 kHz.
    /// </summary>
    internal static int TargetSampleRate(int sourceSampleRate)
        => sourceSampleRate is > 0 and <= 48000 ? sourceSampleRate : 44100;

    /// <summary>What a Shuffle gets, and what the AAC conversion falls back to when no rate was chosen.</summary>
    internal const int DefaultAacKbps = 256;

    /// <summary>
    /// Whether this track is converted to AAC to save room: the plan asked for it, and the file isn't already
    /// AAC or MP3 at or below that rate. Re-encoding an already-small file only costs quality, so it is copied.
    /// </summary>
    internal static bool ShrinksToAac(string sourceFile, string extension, int? aacKbps)
    {
        if (aacKbps is not { } target)
        {
            return false;
        }
        if (!extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".aac", StringComparison.OrdinalIgnoreCase))
        {
            return true;   // lossless or a format the iPod can't take: converting is the whole point
        }
        if (IsAlacFile(sourceFile))
        {
            return true;
        }
        try
        {
            using var f = TagLib.File.Create(sourceFile);
            return f.Properties.AudioBitrate > target;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// The host-side half of an import: produce the iPod-compatible file for this source, or null
    /// when the source is used as-is. Pure CPU + temp-file work with no device or database access,
    /// so a sync can run several of these in parallel while the single USB writer drains them.
    /// The caller owns the returned temp file (ImportAsync deletes it when handed over).
    /// </summary>
    public static async Task<string?> PrepareCompatibleFileAsync(string sourceFile, string ffmpegPath, string? generation, CancellationToken ct = default, int? aacKbps = null)
    {
        var ext = Path.GetExtension(sourceFile);
        bool shrink = ShrinksToAac(sourceFile, ext, aacKbps);
        bool compatible = IsNativelyCompatible(ext) && !shrink;
        bool supportsAlac = generation is not ("1G" or "2G") && !shrink;

        if (compatible && !supportsAlac
            && (ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) || ext.Equals(".m4b", StringComparison.OrdinalIgnoreCase))
            && IsAlacFile(sourceFile))
        {
            compatible = false;
        }

        if (compatible)
        {
            return null;
        }

        int srcLengthMs = 0, srcSampleRate = 0;
        try
        {
            using var tf = TagLib.File.Create(sourceFile);
            srcLengthMs   = (int)tf.Properties.Duration.TotalMilliseconds;
            srcSampleRate = tf.Properties.AudioSampleRate;
        }
        catch
        {
            // Unknown length only degrades the progress bar; the transcode itself doesn't need it.
        }

        var produced = Path.Combine(Path.GetTempPath(), "orgz_alac_" + Guid.NewGuid().ToString("N")[..8] + ".m4a");
        if (supportsAlac)
        {
            await TranscodeToAlacAsync(ffmpegPath, sourceFile, produced, TargetSampleRate(srcSampleRate), srcLengthMs, null, ct);
        }
        else
        {
            await TranscodeToAacAsync(ffmpegPath, sourceFile, produced, TargetSampleRate(srcSampleRate), srcLengthMs, null, ct, aacKbps ?? DefaultAacKbps);
        }
        return produced;
    }

    public static async Task<IPodImportResult> ImportAsync(
        string mountPath,
        string sourceFile,
        string ffmpegPath,
        string? generation = null,
        string? fireWireGuid = null,
        Action<string, double>? onProgress = null,   // ("transcode"|"copy", 0..1) - each phase runs its own 0..1
        string? preparedFile = null,                 // a PrepareCompatibleFileAsync product; ownership transfers here
        CancellationToken ct = default,
        int? aacKbps = null)                         // convert to AAC at this rate rather than keep the source quality
    {
        if (!File.Exists(sourceFile))
        {
            throw new FileNotFoundException("Source track not found.", sourceFile);
        }

        // Refuse generations whose iTunesDB we can't safely write (they need a
        // checksum we don't generate) - better to decline than brick the library view.
        if (!IPodCapabilities.SupportsDatabaseWrite(generation))
        {
            throw new NotSupportedException(
                $"Writing to this iPod ('{generation ?? "unknown"}') isn't supported yet — it requires an iTunesDB checksum OrgZ doesn't generate.");
        }
        if (IPodCapabilities.ChecksumFor(generation) == IPodChecksum.Hash58 && string.IsNullOrWhiteSpace(fireWireGuid))
        {
            throw new InvalidOperationException(
                $"This iPod ('{generation}') needs its FireWireGuid to checksum the iTunesDB (hash58).");
        }

        // --- source tags + audio properties ---
        // Read length/sample-rate from the SOURCE: TagLib reports these reliably for
        // FLAC, whereas the freshly-muxed ALAC output sometimes reads back as 0. The
        // values are codec-invariant for a lossless->lossless transcode anyway.
        // Audiobook-ness is detected here too (container/location, then tags), so every
        // import path - drag-drop, playlist sync, send-to-device - lands a library
        // audiobook as an iPod audiobook without any caller having to say so.
        string? title = null, artist = null, album = null, genre = null;
        int year = 0, trackNo = 0, srcLengthMs = 0, srcSampleRate = 0;
        double? srcReplayGain = null;
        bool isAudiobook = AudiobookDetector.KindForPath(sourceFile) == MediaKind.Audiobook;
        try
        {
            using var tf = TagLib.File.Create(sourceFile);
            title   = NullIfEmpty(tf.Tag.Title) ?? Path.GetFileNameWithoutExtension(sourceFile);
            artist  = NullIfEmpty(tf.Tag.FirstPerformer) ?? NullIfEmpty(tf.Tag.FirstAlbumArtist);
            album   = NullIfEmpty(tf.Tag.Album);
            genre   = NullIfEmpty(tf.Tag.FirstGenre);
            year    = (int)tf.Tag.Year;
            trackNo = (int)tf.Tag.Track;
            srcLengthMs   = (int)tf.Properties.Duration.TotalMilliseconds;
            srcSampleRate = tf.Properties.AudioSampleRate;
            srcReplayGain = double.IsNaN(tf.Tag.ReplayGainTrackGain) ? null : tf.Tag.ReplayGainTrackGain;
            isAudiobook  |= AudiobookDetector.TagsSayAudiobook(tf);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Tag read failed for {Source}; importing with filename only", sourceFile);
            title ??= Path.GetFileNameWithoutExtension(sourceFile);
        }

        // Nano 5G (Hash72) reads the "iTunes Library.itlp" SQLite stack, not the binary
        // iTunesDB - route to the SQLite writer (which re-signs Locations.itdb.cbk).
        if (IPodCapabilities.ChecksumFor(generation) == IPodChecksum.Hash72)
        {
            return await ImportToNano5gAsync(mountPath, sourceFile, ffmpegPath, generation, fireWireGuid,
                title, artist, album, genre, year, trackNo, srcLengthMs, srcSampleRate, isAudiobook, onProgress, preparedFile, ct);
        }

        // --- produce an iPod-compatible file ---
        var ext = Path.GetExtension(sourceFile);
        bool shrink = ShrinksToAac(sourceFile, ext, aacKbps);
        bool compatible = IsNativelyCompatible(ext) && !shrink;
        string targetExt = compatible ? TargetExtension(ext) : ".m4a";

        // The FireWire-era iPod 1G/2G never got ALAC - Apple shipped Apple Lossless decode (mid-2004
        // firmware) to dock-connector models only. Same silent-skip failure the Shuffle 2G showed on
        // metal, so those two transcode to AAC 256k instead, and an ALAC-in-.m4a source (which the
        // extension alone can't reveal) counts as incompatible for them.
        bool supportsAlac = generation is not ("1G" or "2G") && !shrink;
        if (compatible && !supportsAlac
            && (ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) || ext.Equals(".m4b", StringComparison.OrdinalIgnoreCase))
            && IsAlacFile(sourceFile))
        {
            compatible = false;
        }

        // Stock iPods (5G/5.5G) decode ALAC only up to 48 kHz / 16-bit - hi-res
        // (e.g. 96/24) won't play and also overflows the iTunesDB sample-rate field
        // (stored as rate << 16, so anything > 65535 corrupts). Target CD resolution:
        // keep the source rate when it's already <= 48 kHz, otherwise resample to
        // 44.1 kHz, and force 16-bit. That's the lossless ceiling the hardware supports.
        int targetSampleRate = TargetSampleRate(srcSampleRate);

        string producedFile;
        bool producedIsTemp = false;
        if (preparedFile is not null)
        {
            // The pipelined sync already transcoded on a worker; just consume it.
            producedFile = preparedFile;
            producedIsTemp = true;
        }
        else if (compatible)
        {
            producedFile = sourceFile;
        }
        else
        {
            producedFile = Path.Combine(Path.GetTempPath(), "orgz_alac_" + Guid.NewGuid().ToString("N")[..8] + ".m4a");
            producedIsTemp = true;
            var report = onProgress;
            if (supportsAlac)
            {
                await TranscodeToAlacAsync(ffmpegPath, sourceFile, producedFile, targetSampleRate, srcLengthMs, report == null ? null : f => report("transcode", f), ct);
            }
            else
            {
                await TranscodeToAacAsync(ffmpegPath, sourceFile, producedFile, targetSampleRate, srcLengthMs, report == null ? null : f => report("transcode", f), ct, aacKbps ?? DefaultAacKbps);
            }
        }

        try
        {
            // --- copy onto the device ---
            var folder = MusicFolderFor();
            var destDir = Path.Combine(mountPath, "iPod_Control", "Music", folder);
            Directory.CreateDirectory(destDir);

            var destFile = UniqueTrackPath(destDir, targetExt);
            string fileName = Path.GetFileName(destFile);
            var copyReport = onProgress;
            await CopyFileWithProgressAsync(producedFile, destFile, copyReport == null ? null : f => copyReport("copy", f), ct);
            string ipodPath = $":iPod_Control:Music:{folder}:{fileName}";

            // --- output properties ---
            long fileSize = new FileInfo(destFile).Length;
            // Duration is preserved across the transcode; sample rate is whatever we
            // targeted (transcode) or the source's (passthrough). We don't trust
            // TagLib for ALAC properties (it reads sample rate back as 0).
            int lengthMs = srcLengthMs;
            int sampleRate = compatible ? srcSampleRate : targetSampleRate;
            if (lengthMs == 0)
            {
                try
                {
                    using var of = TagLib.File.Create(destFile);
                    lengthMs = (int)of.Properties.Duration.TotalMilliseconds;
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Could not read duration of {Dest}", destFile);
                }
            }
            // Average bitrate (kbps) from the encoded size - meaningful for VBR/lossless,
            // where a single nominal bitrate doesn't exist.
            int bitrate = lengthMs > 0 ? (int)(fileSize * 8L / lengthMs) : 0;

            // --- album art (best-effort): cover -> RGB565 .ithmb + ArtworkDB ---
            // The track's dbid ties the iTunesDB MHIT to the ArtworkDB mhii - and identifies the
            // library file it came from, so a later sync knows this copy is already here.
            ulong dbid = DeviceTrackIdentity.DbidFor(sourceFile);
            var coverFormats = IPodCapabilities.CoverFormatsFor(generation);
            var (hasArt, artSize, _) = await TryWriteArtworkAsync(mountPath, sourceFile, ffmpegPath, dbid, coverFormats, ct);

            // --- iTunesDB: parse -> add -> normalize -> verify -> backup -> atomic write ---
            // (or, under an open batch: add into the one parsed doc and let the batch commit.)
            var dbPath = Path.Combine(mountPath, "iPod_Control", "iTunes", "iTunesDB");
            var batch = ActiveBatch(mountPath);
            var doc = batch?.Doc ?? ITunesDbChunkTree.Parse(File.ReadAllBytes(dbPath));

            uint trackId = ITunesDbWriter.NextTrackId(doc);
            ITunesDbWriter.AddTrack(doc, new NewTrack
            {
                TrackId      = trackId,
                IpodPath     = ipodPath,
                Title        = title,
                Artist       = artist,
                Album        = album,
                Genre        = genre,
                Year         = year,
                TrackNumber  = trackNo,
                FileSize     = fileSize,
                LengthMs     = lengthMs,
                Bitrate      = bitrate,
                SampleRate   = sampleRate,
                DateAddedUtc = DateTime.UtcNow,
                Dbid         = dbid,
                HasArtwork   = hasArt,
                ArtworkSize  = artSize,
                IsAudiobook  = isAudiobook,
                ReplayGainDb = srcReplayGain,   // analyze-at-sync stamps the source before we read it
            });

            if (batch is null)
            {
                var outBytes = CommitDb(doc, dbPath, mountPath, generation, fireWireGuid,
                    verify: (vt, _) => vt.Any(t => t.TrackId == trackId),
                    failureMessage: "Re-parse of the new iTunesDB did not contain the added track; aborting write.");
                _log.Information("Imported '{Title}' as track {Id} -> {IpodPath} ({Bytes} byte DB)", title, trackId, ipodPath, outBytes.Length);
            }
            else
            {
                batch.RecordTrack(trackId);
                _log.Information("Imported '{Title}' as track {Id} -> {IpodPath} (batched)", title, trackId, ipodPath);

                // A whole-library sync runs for hours inside one batch. Writing what it holds every so
                // often means an interruption - a close, a crash, an unplug - costs the last minute of
                // copying, not everything copied so far.
                batch.MaybeCheckpoint();
            }

            return new IPodImportResult(trackId, ipodPath, destFile, title, dbid);
        }
        finally
        {
            if (producedIsTemp && File.Exists(producedFile))
            {
                try { File.Delete(producedFile); } catch { }
            }
        }
    }

    /// <summary>
    /// Writes a user playlist (name + ordered track ids, which must already exist as MHITs)
    /// to the binary iTunesDB, re-checksums (Hash58 when the generation needs it), verifies the
    /// playlist re-parses, backs up the original once, and commits atomically. For Hash72 (Nano 5G)
    /// iPods the SQLite path is used instead (<see cref="Nano5gLibraryWriter.CreatePlaylist"/>).
    /// </summary>
    public static void AddPlaylist(string mountPath, string? generation, string? fireWireGuid, string name, IReadOnlyList<uint> trackIds)
    {
        var dbPath = Path.Combine(mountPath, "iPod_Control", "iTunes", "iTunesDB");
        var batch = ActiveBatch(mountPath);
        var doc = batch?.Doc ?? ITunesDbChunkTree.Parse(File.ReadAllBytes(dbPath));

        ITunesDbWriter.AddPlaylist(doc, name, trackIds);

        if (batch is null)
        {
            var outBytes = CommitDb(doc, dbPath, mountPath, generation, fireWireGuid,
                verify: (_, playlists) => playlists.Any(p => string.Equals(p.Name, name, StringComparison.Ordinal)),
                failureMessage: "Re-parse of the new iTunesDB did not contain the playlist; aborting write.");
            _log.Information("Wrote playlist '{Name}' ({Count} tracks) to iTunesDB ({Bytes} bytes)", name, trackIds.Count, outBytes.Length);
        }
        else
        {
            batch.RecordPlaylist(name);
            _log.Information("Wrote playlist '{Name}' ({Count} tracks) to iTunesDB (batched)", name, trackIds.Count);
        }
    }

    /// <summary>
    /// Renames the iTunesDB master playlist, which iTunes shows as the device name. Call inside
    /// <see cref="DeviceWriteGate"/>. When a batch is open the change goes into the batch's
    /// database: a write straight to the file would be overwritten by the batch's commit.
    /// </summary>
    internal static void RenameMasterPlaylist(string mountPath, string? generation, string? fireWireGuid, string name)
    {
        var batch = ActiveBatch(mountPath);
        if (batch is not null)
        {
            ITunesDbWriter.RenameMasterPlaylists(batch.Doc, name);
            batch.MarkDbDirty();
            return;
        }

        var dbPath = IPodPaths.ITunesDb(mountPath);
        if (File.Exists(dbPath) && new FileInfo(dbPath).Length > 0)
        {
            var doc = ITunesDbChunkTree.Parse(File.ReadAllBytes(dbPath));
            ITunesDbWriter.RenameMasterPlaylists(doc, name);
            CommitDb(doc, dbPath, mountPath, generation, fireWireGuid);
        }
    }

    // ── Binary-tier batch scope ──────────────────────────────
    // One parsed iTunesDB (and one ArtworkDB rebuild) for a whole sync, committed on
    // dispose. The per-track shape re-read, re-serialized, re-hashed and re-verified the
    // entire database once per track, which is what made big Classic syncs slow and what
    // BeginCdbBatch already solves on the Nano 5G tier. The scope is ambient per mount:
    // every ImportAsync / AddPlaylist under it participates.

    private static readonly object _batchGate = new();
    private static readonly Dictionary<string, BinaryBatch> _batches = new(StringComparer.OrdinalIgnoreCase);

    internal static BinaryBatch? ActiveBatch(string mountPath)
    {
        lock (_batchGate)
        {
            return _batches.TryGetValue(mountPath, out var batch) ? batch : null;
        }
    }

    /// <summary>
    /// Opens (or joins) the ambient batch for a mount. Re-entrant like the Nano 5G's CDB batch:
    /// a device plan opens the outer scope and each leg (playlist, entire-library, podcasts)
    /// opens its own inner one, so the inner scopes must fold into the ambient batch and only
    /// the outermost dispose commits. Throwing on nesting made every plan leg on a binary-tier
    /// iPod die instantly with "a batch is already open".
    /// </summary>
    public static IDisposable BeginBinaryBatch(string mountPath, string? generation, string? fireWireGuid)
    {
        lock (_batchGate)
        {
            if (_batches.TryGetValue(mountPath, out var existing))
            {
                existing.Depth++;
                return new NestedBatchScope(existing);
            }

            var batch = new BinaryBatch(mountPath, generation, fireWireGuid);
            _batches.Add(mountPath, batch);
            return batch;
        }
    }

    /// <summary>An inner join on an already-open batch: disposing it only releases the nesting
    /// level; the data commits when the outermost <see cref="BinaryBatch"/> disposes.</summary>
    private sealed class NestedBatchScope(BinaryBatch owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            lock (_batchGate)
            {
                owner.Depth--;
            }
        }
    }

    internal sealed class BinaryBatch(string mountPath, string? generation, string? fireWireGuid) : IDisposable
    {
        /// <summary>Open inner scopes on top of this batch (guarded by _batchGate). The outer
        /// dispose warns if any are still open - a leak means a leg outlived its plan.</summary>
        internal int Depth;

        private ITunesDbDocument? _doc;
        private bool _dbDirty;
        private readonly List<uint> _trackIds = [];
        private readonly List<string> _playlists = [];
        private readonly List<string> _deferredDeletes = [];

        private List<ArtImage>? _artImages;
        private bool _artDirty;
        // .ithmb appends happen live (they're incremental); these remember each file's
        // pre-batch length so a failed COMMIT can trim the unrecorded bytes back off.
        private readonly Dictionary<string, long> _ithmbBaselines = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _ithmbEnds = new(StringComparer.OrdinalIgnoreCase);

        private string DbPath => Path.Combine(mountPath, "iPod_Control", "iTunes", "iTunesDB");
        private string ArtworkDbPath => Path.Combine(mountPath, "iPod_Control", "Artwork", "ArtworkDB");

        /// <summary>The one parsed database every batched mutation works on.</summary>
        internal ITunesDbDocument Doc => _doc ??= ITunesDbChunkTree.Parse(File.ReadAllBytes(DbPath));

        internal void RecordTrack(uint trackId)
        {
            _trackIds.Add(trackId);
            _dbDirty = true;
        }

        internal void RecordPlaylist(string name)
        {
            _playlists.Add(name);
            _dbDirty = true;
        }

        /// <summary>A doc mutation with nothing to positively verify (a removal): still commits.</summary>
        internal void MarkDbDirty() => _dbDirty = true;

        /// <summary>
        /// Defers an audio-file delete until the batch COMMITS. Deleting immediately
        /// while the batched database still lists the track would - on a failed commit -
        /// leave a database pointing at audio that no longer exists.
        /// </summary>
        internal void DeferFileDelete(string path) => _deferredDeletes.Add(path);

        /// <summary>The ArtworkDB's image list, parsed once; batched art appends into it.</summary>
        internal List<ArtImage> ArtImages()
        {
            if (_artImages is null)
            {
                _artImages = [];
                if (File.Exists(ArtworkDbPath))
                {
                    try
                    {
                        _artImages = ArtworkDbWriter.ReadImages(ITunesDbChunkTree.Parse(File.ReadAllBytes(ArtworkDbPath)));
                    }
                    catch (Exception ex)
                    {
                        _log.Warning(ex, "Existing ArtworkDB unreadable; rebuilding from this batch only");
                    }
                }
            }
            return _artImages;
        }

        internal void RecordArtImage(ArtImage image)
        {
            ArtImages().Add(image);
            _artDirty = true;
        }

        /// <summary>
        /// Cover-image identity -> the .ithmb slices already written for it. An album's twelve
        /// tracks share one cover, and every one of them used to render and append its own full
        /// set of thumbnails: on a 29k-track sync that is ~8 GB of duplicate .ithmb bytes (276 KB
        /// per track on a Classic) and an ArtworkDB the firmware then has to crawl - which is what
        /// made album art crawl. A repeat cover now just points a new mhii at the same bytes.
        /// </summary>
        private Dictionary<string, IReadOnlyList<ArtThumb>>? _thumbsByCover;
        private readonly Dictionary<string, IReadOnlyList<ArtThumb>> _coversWrittenThisBatch = new(StringComparer.Ordinal);

        /// <summary>Seeded from the device's own index on first use, so a cover stored by an earlier
        /// sync is reused rather than rendered and appended again.</summary>
        private Dictionary<string, IReadOnlyList<ArtThumb>> ThumbsByCover
            => _thumbsByCover ??= IPodArtworkIndex.LoadCovers(mountPath);

        internal IReadOnlyList<ArtThumb>? ThumbsForCover(string coverHash)
            => ThumbsByCover.GetValueOrDefault(coverHash);

        internal void RememberCover(string coverHash, IReadOnlyList<ArtThumb> thumbs)
        {
            ThumbsByCover[coverHash] = thumbs;
            _coversWrittenThisBatch[coverHash] = thumbs;
        }

        /// <summary>
        /// Batched counterpart of the artwork GC: the removed track's entry leaves the
        /// list this batch rebuilds the ArtworkDB from. Its .ithmb bytes stay orphaned
        /// (a mid-batch compaction would invalidate the offsets of this batch's own
        /// appends) - the next non-batched removal's compaction reclaims them.
        /// </summary>
        internal void RemoveArtForDbid(ulong dbid)
        {
            if (ArtImages().RemoveAll(i => i.Dbid == dbid) > 0)
            {
                _artDirty = true;
            }
        }

        /// <summary>Current append offset for an .ithmb file, tracked so batched appends stack correctly.</summary>
        internal long IthmbEnd(string path)
        {
            if (!_ithmbEnds.TryGetValue(path, out var end))
            {
                end = File.Exists(path) ? new FileInfo(path).Length : 0;
                _ithmbBaselines[path] = end;
                _ithmbEnds[path] = end;
            }
            return end;
        }

        internal void AdvanceIthmb(string path, int bytes) => _ithmbEnds[path] = IthmbEnd(path) + bytes;

        /// <summary>
        /// Sets the recorded end of an .ithmb file to the file's real length. Called after a
        /// failed track's thumbnails are trimmed back off: the next track's offset is taken from
        /// this number, so it must be where the next append really lands.
        /// </summary>
        internal void ResyncIthmb(string path)
        {
            IthmbEnd(path);
            _ithmbEnds[path] = File.Exists(path) ? new FileInfo(path).Length : 0;
        }

        /// <summary>How long a batch holds its changes before <see cref="MaybeCheckpoint"/> writes them out.
        /// A full iTunesDB write takes a second or two on a large iPod; once a minute keeps that to a few
        /// percent of a long sync while bounding what an interruption can lose.</summary>
        internal static TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromSeconds(60);

        private DateTime _lastCommitUtc = DateTime.UtcNow;

        /// <summary>Writes out what the batch holds if <see cref="CheckpointInterval"/> has passed since the last write.</summary>
        internal void MaybeCheckpoint()
        {
            if (DateTime.UtcNow - _lastCommitUtc >= CheckpointInterval)
            {
                Checkpoint();
            }
        }

        /// <summary>
        /// Writes everything the batch holds so far - the iTunesDB, the ArtworkDB, the cover index, the deferred
        /// deletes - and keeps the batch open. The device is then consistent up to this point: the tracks copied
        /// so far are listed, their art is recorded, and nothing is left on the disk that the database doesn't
        /// know about. A checkpoint that fails changes nothing and rolls nothing back: what it held stays
        /// pending, and the next checkpoint or the final commit writes it.
        /// </summary>
        internal bool Checkpoint()
        {
            try
            {
                CommitPending();
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Checkpoint of the batch for {Mount} failed; its changes stay pending for the next write", mountPath);
                return false;
            }

            _trackIds.Clear();
            _playlists.Clear();
            _deferredDeletes.Clear();
            _coversWrittenThisBatch.Clear();
            _dbDirty = false;
            _artDirty = false;

            // What is written is safe: a later failed commit trims the .ithmb files back to here, not further.
            foreach (var (path, end) in _ithmbEnds)
            {
                _ithmbBaselines[path] = end;
            }

            _lastCommitUtc = DateTime.UtcNow;
            return true;
        }

        /// <summary>Writes the pending iTunesDB and ArtworkDB changes, then the deletes that waited on them.</summary>
        private void CommitPending()
        {
            if (_doc is not null && _dbDirty)
            {
                var outBytes = CommitDb(_doc, DbPath, mountPath, generation, fireWireGuid,
                    verify: (tracks, playlists) =>
                        _trackIds.All(id => tracks.Any(t => t.TrackId == id))
                        && _playlists.All(n => playlists.Any(p => string.Equals(p.Name, n, StringComparison.Ordinal))),
                    failureMessage: "Re-parse of the batched iTunesDB was missing something it added; aborting write.");
                _log.Information("Committed batched iTunesDB: {Tracks} track(s), {Playlists} playlist(s), {Bytes} bytes",
                    _trackIds.Count, _playlists.Count, outBytes.Length);
            }

            if (_artDirty && _artImages is not null)
            {
                var doc = ArtworkDbWriter.BuildFromImages(_artImages);
                ITunesDbChunkTree.Normalize(doc.Root);
                var bytes = ITunesDbChunkTree.Serialize(doc);
                ITunesDbChunkTree.Parse(bytes);   // sanity: must re-parse
                AtomicFile.WriteAllBytes(ArtworkDbPath, bytes, backup: ArtworkDbPath + ".orgzbak");
                _log.Information("Committed batched ArtworkDB: {Count} image(s), {Bytes} bytes", _artImages.Count, bytes.Length);

                // Only now are the covers this batch wrote really on the device, so only now
                // does the index learn about them.
                IPodArtworkIndex.Merge(mountPath, _coversWrittenThisBatch);
            }

            // Only a COMMITTED database may lose its audio files (see DeferFileDelete).
            foreach (var path in _deferredDeletes)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Deferred device-file delete failed for {Path}", path);
                }
            }
        }

        public void Dispose()
        {
            lock (_batchGate)
            {
                if (Depth > 0)
                {
                    _log.Warning("Outer binary batch for {Mount} disposed with {Depth} inner scope(s) still open", mountPath, Depth);
                }
                _batches.Remove(mountPath);
            }

            try
            {
                CommitPending();
            }
            catch
            {
                // The commit failed: every .ithmb byte appended during this batch is
                // unrecorded garbage - trim the touched files back to their pre-batch
                // lengths so a retry starts clean.
                foreach (var (path, baseline) in _ithmbBaselines)
                {
                    try
                    {
                        using var trim = new FileStream(path, FileMode.Open, FileAccess.Write);
                        trim.SetLength(baseline);
                    }
                    catch
                    {
                        // Best-effort rollback.
                    }
                }
                throw;
            }
        }
    }

    /// <summary>One downloaded episode to push: local file + the metadata for its podcast MHIT.</summary>
    public sealed record PodcastEpisodeImport(string LocalFile, string Title, string Show, string? Description, string? RssUrl, DateTime PubDateUtc, int LengthMs, string? CoverImagePath = null);

    /// <summary>
    /// Pushes downloaded episodes into one parsed binary iTunesDB. Natively playable files
    /// (MP3/AAC/WAV/AIFF) copy as-is; anything else (OGG/Opus/FLAC/...) transcodes first -
    /// ALAC for dock-connector models, AAC 256k for the 1G/2G that silently skip ALAC - so
    /// an unplayable codec can never land on the device with a database row pointing at it.
    /// Episode artwork (the feed cover, falling back to embedded art) renders into the
    /// ArtworkDB the same way the music path does. Normalizes/checksums/verifies/backs-up
    /// and writes a single time. Returns the number of episodes written.
    /// </summary>
    public static async Task<int> AddPodcastEpisodesAsync(string mountPath, string? generation, string? fireWireGuid, IReadOnlyList<PodcastEpisodeImport> episodes, string ffmpegPath, Action<int, int>? onProgress = null, CancellationToken ct = default)
    {
        if (episodes.Count == 0)
        {
            return 0;
        }

        var folder = MusicFolderFor();
        var destDir = Path.Combine(mountPath, "iPod_Control", "Music", folder);
        Directory.CreateDirectory(destDir);

        var dbPath = Path.Combine(mountPath, "iPod_Control", "iTunes", "iTunesDB");
        if (!File.Exists(dbPath))
        {
            // No binary iTunesDB here - either an empty/non-iTunes iPod or a SQLite-DB model
            // (Nano 5G+), which this Hash58 path doesn't handle. Fail clearly, don't crash.
            throw new FileNotFoundException($"This iPod has no iTunesDB at '{dbPath}'. Podcast sync currently needs an iTunes-format (binary) database.", dbPath);
        }
        // Under an open batch this joins its one doc (a private parse would miss the
        // batch's uncommitted adds and the batch commit would clobber these episodes).
        var batch = ActiveBatch(mountPath);
        ITunesDbDocument doc;
        byte[] dedupBytes;
        if (batch is null)
        {
            dedupBytes = File.ReadAllBytes(dbPath);
            doc = ITunesDbChunkTree.Parse(dedupBytes);
        }
        else
        {
            doc = batch.Doc;
            ITunesDbChunkTree.Normalize(doc.Root);
            dedupBytes = ITunesDbChunkTree.Serialize(doc);
        }

        // Idempotent re-sync: episodes already on the device (matched by show + title) are skipped so
        // re-syncing the same downloads doesn't duplicate them. Podcast tracks are written with
        // Album = show name, which is the dedup key used below. Reads the same bytes the parse used -
        // no second trip through the file.
        ITunesDbReader.ReadAll(dedupBytes, mountPath, out var existingTracks, out _);
        var existing = new HashSet<(string Show, string Title)>(
            existingTracks.Select(t => (t.Album ?? string.Empty, t.Title ?? string.Empty)));

        // Same codec rules as the music import: 1G/2G silently skip ALAC, so they get AAC.
        bool supportsAlac = generation is not ("1G" or "2G");
        var coverFormats = IPodCapabilities.CoverFormatsFor(generation);

        int added = 0;
        var podcastEntries = new List<(string Show, uint TrackId)>(episodes.Count);
        for (int i = 0; i < episodes.Count; i++)
        {
            var ep = episodes[i];
            onProgress?.Invoke(i + 1, episodes.Count);
            if (existing.Contains((ep.Show, ep.Title)))
            {
                continue;
            }

            var ext = Path.GetExtension(ep.LocalFile);
            bool needsTranscode = !IsNativelyCompatible(ext)
                || (!supportsAlac
                    && (ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) || ext.Equals(".m4b", StringComparison.OrdinalIgnoreCase))
                    && IsAlacFile(ep.LocalFile));

            string produced = ep.LocalFile;
            bool producedIsTemp = false;
            string? destFile = null;
            try
            {
                if (needsTranscode)
                {
                    produced = Path.Combine(Path.GetTempPath(), "orgz_pcast_" + Guid.NewGuid().ToString("N")[..8] + ".m4a");
                    producedIsTemp = true;
                    if (supportsAlac)
                    {
                        await TranscodeToAlacAsync(ffmpegPath, ep.LocalFile, produced, 44100, ep.LengthMs, null, ct);
                    }
                    else
                    {
                        await TranscodeToAacAsync(ffmpegPath, ep.LocalFile, produced, 44100, ep.LengthMs, null, ct);
                    }
                }

                destFile = UniqueTrackPath(destDir, producedIsTemp ? ".m4a" : ext.ToLowerInvariant());
                var fileName = Path.GetFileName(destFile);
                File.Copy(produced, destFile);

                // Episode artwork: the feed's cover first (podcasts rarely embed art), else the
                // audio file's embedded cover. The dbid ties the MHIT to the ArtworkDB mhii.
                ulong dbid = DeviceTrackIdentity.DbidFor(ep.LocalFile);
                var artSource = !string.IsNullOrEmpty(ep.CoverImagePath) && File.Exists(ep.CoverImagePath)
                    ? ep.CoverImagePath
                    : ep.LocalFile;
                var (hasArt, artSize, _) = await TryWriteArtworkAsync(mountPath, artSource, ffmpegPath, dbid, coverFormats, ct);

                uint trackId = ITunesDbWriter.NextTrackId(doc);
                // addToMasterPlaylists:false - podcasts must NOT be in the Library/MPL, so they
                // surface only under Podcasts (per the iTunesDB spec).
                ITunesDbWriter.AddTrack(doc, new NewTrack
                {
                    TrackId      = trackId,
                    IpodPath     = $":iPod_Control:Music:{folder}:{fileName}",
                    Title        = ep.Title,
                    Artist       = ep.Show,
                    Album        = ep.Show,
                    FileSize     = new FileInfo(destFile).Length,
                    LengthMs     = Podcast.EpisodeLength.OrMeasured(ep.LengthMs, destFile),
                    DateAddedUtc = DateTime.UtcNow,
                    Dbid         = dbid,
                    IsPodcast    = true,
                    Description  = ep.Description,
                    PodcastRss   = ep.RssUrl,
                    TimeReleased = ep.PubDateUtc,
                    HasArtwork   = hasArt,
                    ArtworkSize  = artSize,
                }, addToMasterPlaylists: false);
                podcastEntries.Add((ep.Show, trackId));
                existing.Add((ep.Show, ep.Title));
                added++;
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Failed to add podcast {File}", ep.LocalFile);
                // Don't strand copied audio with no database row behind it - failed
                // imports used to grow the Music folder with unreachable files forever.
                if (destFile is not null)
                {
                    try { File.Delete(destFile); } catch { /* best-effort */ }
                }
            }
            finally
            {
                if (producedIsTemp)
                {
                    try { File.Delete(produced); } catch { /* best-effort temp cleanup */ }
                }
            }
        }

        if (added == 0)
        {
            return 0;
        }

        // Build the Podcasts playlist: per-show group headers (groupflag=256) + grouped episodes.
        // That show hierarchy is what the iPod's Podcasts menu actually renders.
        ITunesDbWriter.EnsurePodcastPlaylist(doc, podcastEntries);

        if (batch is null)
        {
            var outBytes = CommitDb(doc, dbPath, mountPath, generation, fireWireGuid,
                verify: (vt, _) => vt.Count > 0,
                failureMessage: "Re-parse of the new iTunesDB produced no tracks; aborting write.");
            _log.Information("Imported {Added} podcast episode(s) to iTunesDB ({Bytes} bytes)", added, outBytes.Length);
        }
        else
        {
            foreach (var (_, trackId) in podcastEntries)
            {
                batch.RecordTrack(trackId);
            }
            _log.Information("Imported {Added} podcast episode(s) to iTunesDB (batched)", added);
        }

        return added;
    }

    /// <summary>
    /// Heals a device whose tracks predate the media_type fix (they'd stay invisible in the
    /// iPod's Artists/Albums/Genres menus forever otherwise). Joins the ambient batch when a sync
    /// has one open, so the repair rides that batch's single commit; standalone otherwise.
    /// Returns the number of tracks healed.
    /// </summary>
    public static int RepairMissingMediaTypes(string mountPath, string? generation, string? fireWireGuid)
    {
        var dbPath = Path.Combine(mountPath, "iPod_Control", "iTunes", "iTunesDB");
        if (!File.Exists(dbPath))
        {
            return 0;
        }

        var batch = ActiveBatch(mountPath);
        var doc = batch?.Doc ?? ITunesDbChunkTree.Parse(File.ReadAllBytes(dbPath));

        int healed = ITunesDbWriter.RepairMissingMediaTypes(doc);
        if (healed == 0)
        {
            return 0;
        }

        if (batch is not null)
        {
            batch.MarkDbDirty();
        }
        else
        {
            CommitDb(doc, dbPath, mountPath, generation, fireWireGuid,
                verify: (tracks, _) => tracks.Count > 0,
                failureMessage: "Re-parse of the repaired iTunesDB produced no tracks; aborting write.");
        }

        _log.Information("Repaired media_type on {Count} track(s) at {Mount}", healed, mountPath);
        return healed;
    }

    /// <summary>One track on the device that has no cover stored.</summary>
    /// <param name="Dbid">Links the track to its ArtworkDB entry.</param>
    public sealed record MissingArtworkTrack(ulong Dbid, string? Artist, string? Title, string? Album, int LengthMs);

    /// <summary>
    /// Lists the device's tracks that have no artwork: either the track never claimed any, or it
    /// claims some but the ArtworkDB has no entry for its dbid (which is what a run of failed
    /// artwork writes leaves behind - the .ithmb had filled up, so the pictures were never stored).
    /// </summary>
    public static List<MissingArtworkTrack> FindTracksMissingArtwork(string mountPath)
    {
        var dbPath = Path.Combine(mountPath, "iPod_Control", "iTunes", "iTunesDB");
        var artPath = Path.Combine(mountPath, "iPod_Control", "Artwork", "ArtworkDB");
        var missing = new List<MissingArtworkTrack>();
        if (!File.Exists(dbPath))
        {
            return missing;
        }

        var doc = ITunesDbChunkTree.Parse(File.ReadAllBytes(dbPath));
        var withArt = new HashSet<ulong>();
        if (File.Exists(artPath))
        {
            try
            {
                foreach (var image in ArtworkDbWriter.ReadImages(ITunesDbChunkTree.Parse(File.ReadAllBytes(artPath))))
                {
                    withArt.Add(image.Dbid);
                }
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "ArtworkDB at {Path} unreadable; treating every track as missing art", artPath);
            }
        }

        foreach (var mhit in TrackMhits(doc))
        {
            var dbid = ReadDbid(mhit);
            if (dbid == 0 || withArt.Contains(dbid))
            {
                continue;
            }
            missing.Add(new MissingArtworkTrack(
                dbid,
                ITunesDbWriter.ReadMhodString(mhit, 4),
                ITunesDbWriter.ReadMhodString(mhit, 1),
                ITunesDbWriter.ReadMhodString(mhit, 3),
                mhit.Header.Length >= 0x2C ? mhit.ReadHeaderInt32(0x28) : 0));
        }

        return missing;
    }

    /// <summary>
    /// Adds the missing covers back. <paramref name="findSourceFile"/> maps a device track to the
    /// library file it came from (the device only stores renamed copies, so the original is where
    /// the picture comes from); returning null skips that track. Everything rides one batch, so the
    /// database is written once at the end.
    /// </summary>
    public static async Task<(int Filled, int NoSource, int Failed)> BackfillArtworkAsync(
        string mountPath, string? generation, string? fireWireGuid, string ffmpegPath,
        Func<MissingArtworkTrack, string?> findSourceFile,
        Action<int, int>? onProgress = null, CancellationToken ct = default)
    {
        var missing = FindTracksMissingArtwork(mountPath);
        if (missing.Count == 0)
        {
            return (0, 0, 0);
        }

        var coverFormats = IPodCapabilities.CoverFormatsFor(generation);
        if (coverFormats.Count == 0)
        {
            _log.Information("No validated artwork formats for {Generation}; nothing to backfill", generation);
            return (0, 0, 0);
        }

        int filled = 0, noSource = 0, failed = 0;
        using (BeginBinaryBatch(mountPath, generation, fireWireGuid))
        {
            var batch = ActiveBatch(mountPath)!;
            var byDbid = TrackMhits(batch.Doc).ToDictionary(ReadDbid, m => m);

            for (int i = 0; i < missing.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                onProgress?.Invoke(i + 1, missing.Count);

                var track = missing[i];
                var source = findSourceFile(track);
                if (string.IsNullOrEmpty(source) || !File.Exists(source))
                {
                    noSource++;
                    continue;
                }

                try
                {
                    var (ok, artSize, _) = await TryWriteArtworkAsync(mountPath, source, ffmpegPath, track.Dbid, coverFormats, ct);
                    if (!ok)
                    {
                        failed++;
                        continue;
                    }

                    // The track has to advertise the art or the firmware never looks it up.
                    if (byDbid.TryGetValue(track.Dbid, out var mhit))
                    {
                        mhit.Header[0xA4] = 1;
                        mhit.WriteHeaderInt32(0x7C, 1);
                        mhit.WriteHeaderInt32(0x80, artSize);
                        batch.MarkDbDirty();
                    }
                    filled++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Could not restore artwork for {Title}", track.Title);
                    failed++;
                }
            }
        }

        _log.Information("Artwork backfill on {Mount}: {Filled} restored, {NoSource} without a library file, {Failed} failed",
            mountPath, filled, noSource, failed);
        return (filled, noSource, failed);
    }

    /// <summary>The track dataset's mhits. They hang directly off the mhsd in this chunk model -
    /// the mhlt list header is a sibling, not their parent.</summary>
    private static IEnumerable<ITunesDbChunk> TrackMhits(ITunesDbDocument doc)
        => doc.Root.Children
            .Where(c => c.Magic == "mhsd" && c.ReadHeaderInt32(0x0C) == 1)
            .SelectMany(mhsd => mhsd.Children)
            .Where(c => c.Magic == "mhit");

    private static ulong ReadDbid(ITunesDbChunk mhit)
    {
        if (mhit.Header.Length < 0x78)
        {
            return 0;
        }
        ulong dbid = 0;
        for (int i = 7; i >= 0; i--)
        {
            dbid = (dbid << 8) | mhit.Header[0x70 + i];
        }
        return dbid;
    }

    /// <summary>
    /// Extracts the source's embedded cover, renders each thumbnail size in
    /// <paramref name="coverFormats"/> as raw RGB565-LE into
    /// iPod_Control/Artwork/F{id}_1.ithmb, and writes an ArtworkDB linking
    /// <paramref name="dbid"/> to them. Returns (false, 0) and writes nothing when
    /// the generation has no validated art formats or the source has no cover art.
    /// </summary>
    private static async Task<(bool ok, int artworkSize, int imageId)> TryWriteArtworkAsync(
        string mountPath, string sourceFile, string ffmpegPath, ulong dbid,
        IReadOnlyList<(int FormatId, int Width, int Height)> coverFormats, CancellationToken ct)
    {
        if (coverFormats.Count == 0)
        {
            return (false, 0, 0);   // generation without validated artwork formats - import without art
        }

        try
        {
            var artDir = Path.Combine(mountPath, "iPod_Control", "Artwork");
            Directory.CreateDirectory(artDir);
            var dbPath = Path.Combine(artDir, "ArtworkDB");
            var batch = ActiveBatch(mountPath);

            // Same cover as a track earlier in this sync? Reuse its .ithmb bytes: no ffmpeg
            // renders, no appends, just another mhii pointing at the same offsets.
            var coverHash = batch is null ? null : EmbeddedCoverHash(sourceFile);
            if (coverHash is not null && batch!.ThumbsForCover(coverHash) is { } shared)
            {
                int sharedSize = shared.Sum(t => t.ImageSize);
                int sharedId = ArtworkDbWriter.NextImageId(batch.ArtImages());
                batch.RecordArtImage(new ArtImage(dbid, sharedId, shared, sharedSize));
                return (true, sharedSize, sharedId);
            }

            // ── Stage phase: extract and validate every format before touching any
            // .ithmb. The old per-format append meant a failure on format 2 left
            // format 1's bytes stranded in its file - unrecorded garbage that grew
            // forever across failed imports.
            var stagedThumbs = new List<(int FormatId, int W, int H, byte[] Raw)>();
            foreach (var (formatId, w, h) in coverFormats)
            {
                int expected = w * h * 2;
                var stagedPath = Path.Combine(artDir, $"F{formatId}_1.ithmb.new");
                if (!await ExtractRgb565Async(ffmpegPath, sourceFile, w, h, stagedPath, ct))
                {
                    return (false, 0, 0);   // no cover stream / ffmpeg failed - nothing appended
                }
                var raw = await File.ReadAllBytesAsync(stagedPath, ct);
                File.Delete(stagedPath);
                if (raw.Length != expected)
                {
                    _log.Warning("Thumbnail F{Fmt} is {Actual}B, expected {Expected}B", formatId, raw.Length, expected);
                    return (false, 0, 0);
                }
                stagedThumbs.Add((formatId, w, h, raw));
            }

            // Read existing entries so we APPEND this track's art rather than clobber
            // every other track's (the from-scratch Build would otherwise drop them).
            // Under a batch the list is parsed once and carried across tracks.
            List<ArtImage> existing;
            if (batch is not null)
            {
                existing = batch.ArtImages();
            }
            else
            {
                existing = [];
                if (File.Exists(dbPath))
                {
                    try
                    {
                        existing = ArtworkDbWriter.ReadImages(ITunesDbChunkTree.Parse(File.ReadAllBytes(dbPath)));
                    }
                    catch (Exception ex)
                    {
                        _log.Warning(ex, "Existing ArtworkDB unreadable; rebuilding from this track only");
                        existing = [];
                    }
                }
            }
            int imageId = ArtworkDbWriter.NextImageId(existing);

            // ── Append phase: every format validated, so appends only fail on I/O -
            // and then everything appended by this call rolls back together.
            var appended = new List<(string Path, long Offset)>();
            var thumbs = new List<ArtThumb>();
            int totalSize = 0;
            try
            {
                foreach (var (formatId, w, h, raw) in stagedThumbs)
                {
                    // Newest file for this format, rolling to the next one when this thumbnail would
                    // push it past the FAT32 ceiling. iTunes does the same; a single ever-growing
                    // file stopped dead at 4 GiB on a 29k-track library and every cover after that
                    // was silently lost.
                    int fileIndex = IPodArtworkFiles.NewestFileIndex(artDir, formatId);
                    var ithmb = Path.Combine(artDir, IPodArtworkFiles.FileName(formatId, fileIndex));
                    long offset = batch?.IthmbEnd(ithmb) ?? (File.Exists(ithmb) ? new FileInfo(ithmb).Length : 0);
                    if (IPodArtworkFiles.WouldOverflow(offset, raw.Length))
                    {
                        fileIndex++;
                        ithmb = Path.Combine(artDir, IPodArtworkFiles.FileName(formatId, fileIndex));
                        offset = batch?.IthmbEnd(ithmb) ?? 0;
                        _log.Information("Artwork format {Format} rolls over to {File} (previous file at the size ceiling)", formatId, Path.GetFileName(ithmb));
                    }

                    // Recorded BEFORE the write: a write that fails part-way has still made the
                    // file longer, and the rollback must take those bytes back off too.
                    appended.Add((ithmb, offset));

                    await using (var fs = new FileStream(ithmb, FileMode.Append, FileAccess.Write))
                    {
                        await fs.WriteAsync(raw, ct);
                        await fs.FlushAsync(ct);
                    }

                    batch?.AdvanceIthmb(ithmb, raw.Length);
                    thumbs.Add(new ArtThumb(formatId, w, h, (int)offset, raw.Length, fileIndex));
                    totalSize += raw.Length;
                }
            }
            catch
            {
                RollBackThumbnailAppends(appended, batch);
                throw;
            }

            var image = new ArtImage(dbid, imageId, thumbs, totalSize);

            if (batch is not null)
            {
                if (coverHash is not null)
                {
                    batch.RememberCover(coverHash, thumbs);
                }
                batch.RecordArtImage(image);
                _log.Information("Staged ArtworkDB image {ImageId} (+{Count} thumbnails, {Bytes}B) into the open batch", imageId, thumbs.Count, totalSize);
                return (true, totalSize, imageId);
            }

            var allImages = new List<ArtImage>(existing) { image };
            var doc = ArtworkDbWriter.BuildFromImages(allImages);
            ITunesDbChunkTree.Normalize(doc.Root);
            var bytes = ITunesDbChunkTree.Serialize(doc);
            ITunesDbChunkTree.Parse(bytes);   // sanity: must re-parse

            AtomicFile.WriteAllBytes(dbPath, bytes, backup: dbPath + ".orgzbak");

            _log.Information("Wrote ArtworkDB image {ImageId} (+{Count} thumbnails, {Bytes}B); {Total} image(s) total", imageId, thumbs.Count, totalSize, allImages.Count);
            return (true, totalSize, imageId);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Artwork generation failed; importing without art");
            return (false, 0, 0);
        }
    }

    /// <summary>
    /// Takes one track's thumbnails back off the .ithmb files after its artwork failed, newest
    /// first, so each file ends where it did before the track. Under a batch the recorded end of
    /// each file is then read back from disk: the next track's offset comes from that number, and
    /// a number left ahead of the file made every later cover in the sync point at the wrong bytes.
    /// </summary>
    internal static void RollBackThumbnailAppends(IReadOnlyList<(string Path, long Offset)> appended, BinaryBatch? batch)
    {
        for (int i = appended.Count - 1; i >= 0; i--)
        {
            var (path, offset) = appended[i];
            try
            {
                if (File.Exists(path))
                {
                    using var trim = new FileStream(path, FileMode.Open, FileAccess.Write);
                    trim.SetLength(offset);
                }
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Could not trim {Path} back to {Offset} after a failed artwork write", path, offset);
            }

            batch?.ResyncIthmb(path);
        }
    }

    /// <summary>
    /// Identity of a file's embedded cover: SHA-256 of the first picture's bytes, or null when
    /// there is none (or the tags won't read). Null simply disables sharing for that track, so a
    /// file ffmpeg can decode but TagLib can't still gets its own artwork the slow way.
    /// </summary>
    private static string? EmbeddedCoverHash(string sourceFile)
    {
        try
        {
            using var tf = TagLib.File.Create(sourceFile);
            var picture = tf.Tag.Pictures?.FirstOrDefault();
            var data = picture?.Data?.Data;
            if (data is null || data.Length == 0)
            {
                return null;
            }
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> ExtractRgb565Async(string ffmpegPath, string source, int w, int h, string dest, CancellationToken ct)
    {
        if (await RunFfmpegRenderAsync(ffmpegPath, source, w, h, dest, ct))
        {
            return true;
        }

        // Some covers decode perfectly on their own but not while still inside the audio file -
        // ffmpeg rejects the packet ("Invalid data found") and produces no frame, which cost a
        // whole album its artwork. Copying the picture out untouched first, then rendering that,
        // reads the same bytes by a path the decoder accepts.
        var lifted = Path.Combine(Path.GetTempPath(), "orgz_cover_" + Guid.NewGuid().ToString("N")[..8] + ".img");
        try
        {
            if (!await RunFfmpegAsync(ffmpegPath, ct, "-y", "-i", source, "-map", "0:v:0", "-frames:v", "1", "-c:v", "copy", "-f", "image2", lifted)
                || !File.Exists(lifted) || new FileInfo(lifted).Length == 0)
            {
                _log.Warning("ffmpeg could not lift the embedded cover out of {Source}", source);
                return false;
            }

            return await RunFfmpegRenderAsync(ffmpegPath, lifted, w, h, dest, ct);
        }
        finally
        {
            try { File.Delete(lifted); } catch { /* best-effort temp cleanup */ }
        }
    }

    /// <summary>Renders <paramref name="source"/>'s first video stream to a raw RGB565 thumbnail.</summary>
    private static Task<bool> RunFfmpegRenderAsync(string ffmpegPath, string source, int w, int h, string dest, CancellationToken ct)
        => RunFfmpegAsync(ffmpegPath, ct,
            "-y", "-i", source,
            "-map", "0:v:0",            // embedded cover (attached picture)
            "-frames:v", "1",
            "-vf", $"scale={w}:{h}",
            "-pix_fmt", "rgb565le",
            "-f", "rawvideo",
            dest);

    /// <summary>Runs ffmpeg with the given arguments; true when it exits cleanly.</summary>
    private static async Task<bool> RunFfmpegAsync(string ffmpegPath, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg (artwork).");
        _ = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return proc.ExitCode == 0;
    }

    /// <summary>
    /// Nano 5G (Hash72) podcast import: the SQLite sibling of <see cref="AddPodcastEpisodes"/>.
    /// Passes MP3/AAC through (transcodes anything else to ALAC), copies each episode under
    /// iPod_Control/Music, and writes it via <see cref="Nano5gLibraryWriter.AddPodcastEpisode"/>
    /// (media_kind=4 + the Podcasts container). Returns the number of episodes written.
    /// </summary>
    public static async Task<int> AddPodcastEpisodesNano5gAsync(
        string mountPath, IReadOnlyList<PodcastEpisodeImport> episodes, string ffmpegPath, string? fireWireGuid,
        Action<int, int>? onProgress = null, CancellationToken ct = default)
    {
        if (episodes.Count == 0)
        {
            return 0;
        }

        var itlp = Path.Combine(mountPath, "iPod_Control", "iTunes", "iTunes Library.itlp");
        var writer = new Nano5gLibraryWriter(itlp, fireWireGuid);
        var folder = MusicFolderFor();
        var destDir = Path.Combine(mountPath, "iPod_Control", "Music", folder);
        Directory.CreateDirectory(destDir);

        // One CDB regeneration for the whole batch instead of one per episode - each regeneration
        // re-reads the entire on-device library and recompresses + re-signs the iTunesCDB.
        using var cdbBatch = writer.BeginCdbBatch();

        int added = 0;
        for (int i = 0; i < episodes.Count; i++)
        {
            var ep = episodes[i];
            onProgress?.Invoke(i + 1, episodes.Count);

            // Idempotent re-sync: skip episodes already on the device so syncing the same
            // downloads again doesn't duplicate them (checked before any transcode/copy).
            if (writer.PodcastEpisodeExists(ep.Show, ep.Title))
            {
                continue;
            }

            var ext = Path.GetExtension(ep.LocalFile).ToLowerInvariant();
            int audioFormat, extFourCc;
            string kindString, targetExt;
            string produced = ep.LocalFile;
            bool producedIsTemp = false;

            if (ext == ".mp3")
            {
                audioFormat = 301; extFourCc = 0x4D503320; kindString = "MPEG audio file"; targetExt = ".mp3";
            }
            else if (ext is ".m4a" or ".m4b" or ".aac")
            {
                audioFormat = 502; extFourCc = 0x4D344120; kindString = "MPEG-4 audio file"; targetExt = ".m4a";
            }
            else   // FLAC/WAV/OGG/etc → ALAC (lossless), same as the music path
            {
                audioFormat = 502; extFourCc = 0x4D344120; kindString = "Apple Lossless audio file"; targetExt = ".m4a";
                produced = Path.Combine(Path.GetTempPath(), "orgz_pcast_" + Guid.NewGuid().ToString("N")[..8] + ".m4a");
                producedIsTemp = true;
                await TranscodeToAlacAsync(ffmpegPath, ep.LocalFile, produced, 44100, 0, null, ct);
            }

            try
            {
                var destFile = UniqueTrackPath(destDir, targetExt);
                var fileName = Path.GetFileName(destFile);
                File.Copy(produced, destFile);

                long fileSize = new FileInfo(destFile).Length;
                int lengthMs = ep.LengthMs;
                int sampleRate = 44100;
                int channels = 2;
                try
                {
                    using var of = TagLib.File.Create(destFile);
                    if (lengthMs == 0) { lengthMs = (int)of.Properties.Duration.TotalMilliseconds; }
                    if (of.Properties.AudioSampleRate > 0) { sampleRate = of.Properties.AudioSampleRate; }
                    if (of.Properties.AudioChannels > 0) { channels = of.Properties.AudioChannels; }
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Could not read audio properties of {Dest}", destFile);
                }
                int bitrate = lengthMs > 0 ? (int)(fileSize * 8L / lengthMs) : 192;

                long pid = writer.AddPodcastEpisode(new Nano5gLibraryWriter.PodcastInsert(
                    Title: ep.Title,
                    ShowName: ep.Show,
                    Description: ep.Description,
                    FeedUrl: ep.RssUrl,
                    ExternalGuid: null,
                    ReleasedUtc: ep.PubDateUtc,
                    DurationMs: lengthMs,
                    AudioFormat: audioFormat,
                    BitRate: bitrate,
                    SampleRate: sampleRate,
                    Channels: channels,
                    FileSize: fileSize,
                    LocationRelative: $"{folder}/{fileName}",
                    ExtensionFourCc: extFourCc,
                    KindString: kindString));

                // Episode artwork: prefer the show/episode cover from the feed (podcasts often carry no
                // embedded art), falling back to the audio file's embedded cover. Either way it's
                // rendered into the ArtworkDB + linked to the item, exactly the way the music path does.
                var artSource = !string.IsNullOrEmpty(ep.CoverImagePath) && File.Exists(ep.CoverImagePath)
                    ? ep.CoverImagePath
                    : ep.LocalFile;
                var (hasArt, _, imageId) = await TryWriteArtworkAsync(
                    mountPath, artSource, ffmpegPath, (ulong)pid, IPodCapabilities.CoverFormatsFor("Nano 5G"), ct);
                if (hasArt)
                {
                    writer.SetArtwork(pid, imageId);
                }
                added++;
            }
            finally
            {
                if (producedIsTemp)
                {
                    try { File.Delete(produced); } catch { /* best-effort temp cleanup */ }
                }
            }
        }

        _log.Information("Nano 5G: added {Count} podcast episode(s)", added);
        return added;
    }

    /// <summary>
    /// Nano 5G import path: the device reads the "iTunes Library.itlp" SQLite stack, not the binary
    /// iTunesDB. We ensure an MP3 (the format proven on-device; the Nano 5G's own library is MP3),
    /// copy it under iPod_Control/Music, then insert the row via <see cref="Nano5gLibraryWriter"/>,
    /// which re-signs Locations.itdb.cbk. ALAC/AAC-native playback and artwork are follow-ups.
    /// </summary>
    private static async Task<IPodImportResult> ImportToNano5gAsync(
        string mountPath, string sourceFile, string ffmpegPath, string? generation, string? fireWireGuid,
        string? title, string? artist, string? album, string? genre,
        int year, int trackNo, int srcLengthMs, int srcSampleRate, bool isAudiobook,
        Action<string, double>? onProgress, string? preparedFile, CancellationToken ct)
    {
        // The Nano 5G plays MP3 and MP4-container AAC/ALAC. Pass those through; transcode anything
        // else (FLAC/WAV/AIFF) to ALAC so it stays lossless - never down to MP3.
        var ext = Path.GetExtension(sourceFile).ToLowerInvariant();
        bool passthrough = ext is ".mp3" or ".m4a" or ".m4b" or ".aac";

        int audioFormat, extFourCc;
        string kindString, targetExt;
        string produced = sourceFile;
        bool producedIsTemp = false;
        int recordedSampleRate = srcSampleRate > 0 ? srcSampleRate : 44100;

        if (ext == ".mp3")
        {
            audioFormat = 301; extFourCc = 0x4D503320; kindString = "MPEG audio file"; targetExt = ".mp3";
        }
        else if (passthrough)   // .m4a/.m4b/.aac - already an MP4-container codec the iPod plays
        {
            audioFormat = 502; extFourCc = 0x4D344120; kindString = "MPEG-4 audio file"; targetExt = ".m4a";
        }
        else if (preparedFile is not null)   // a pipeline worker already made the ALAC
        {
            audioFormat = 502; extFourCc = 0x4D344120; kindString = "Apple Lossless audio file"; targetExt = ".m4a";
            recordedSampleRate = TargetSampleRate(srcSampleRate);
            produced = preparedFile;
            producedIsTemp = true;
        }
        else                     // FLAC/WAV/AIFF/etc → ALAC (lossless)
        {
            audioFormat = 502; extFourCc = 0x4D344120; kindString = "Apple Lossless audio file"; targetExt = ".m4a";
            recordedSampleRate = TargetSampleRate(srcSampleRate);
            produced = Path.Combine(Path.GetTempPath(), "orgz_alac_" + Guid.NewGuid().ToString("N")[..8] + ".m4a");
            producedIsTemp = true;
            var report = onProgress;
            await TranscodeToAlacAsync(ffmpegPath, sourceFile, produced, recordedSampleRate, srcLengthMs, report == null ? null : f => report("transcode", f), ct);
        }

        try
        {
            var folder = MusicFolderFor();
            var destDir = Path.Combine(mountPath, "iPod_Control", "Music", folder);
            Directory.CreateDirectory(destDir);
            var destFile = UniqueTrackPath(destDir, targetExt);
            var fileName = Path.GetFileName(destFile);
            var copyReport = onProgress;
            await CopyFileWithProgressAsync(produced, destFile, copyReport == null ? null : f => copyReport("copy", f), ct);

            long fileSize = new FileInfo(destFile).Length;
            int lengthMs = srcLengthMs;
            if (lengthMs == 0)
            {
                try
                {
                    using var of = TagLib.File.Create(destFile);
                    lengthMs = (int)of.Properties.Duration.TotalMilliseconds;
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Could not read duration of {Dest}", destFile);
                }
            }
            int bitrate = lengthMs > 0 ? (int)(fileSize * 8L / lengthMs) : 256;

            var itlp = Path.Combine(mountPath, "iPod_Control", "iTunes", "iTunes Library.itlp");
            var writer = new Nano5gLibraryWriter(itlp, fireWireGuid);
            long pid = writer.AddTrack(new Nano5gLibraryWriter.TrackInsert(
                Title: title ?? Path.GetFileNameWithoutExtension(sourceFile),
                Artist: artist ?? "Unknown Artist",
                Album: album ?? "Unknown Album",
                AlbumArtist: null,
                Genre: genre,
                DurationMs: lengthMs,
                TrackNumber: trackNo,
                DiscNumber: 0,
                Year: year,
                AudioFormat: audioFormat,
                BitRate: bitrate,
                SampleRate: recordedSampleRate,
                Channels: 2,
                FileSize: fileSize,
                LocationRelative: $"{folder}/{fileName}",
                ExtensionFourCc: extFourCc,
                KindString: kindString,
                IsAudiobook: isAudiobook));

            // Album art: same ArtworkDB/.ithmb subsystem as the binary path; link it from SQLite via
            // artwork_cache_id -> ArtworkDB image id (Library.itdb isn't checksummed, so no cbk re-sign).
            var (hasArt, _, imageId) = await TryWriteArtworkAsync(
                mountPath, sourceFile, ffmpegPath, (ulong)pid, IPodCapabilities.CoverFormatsFor(generation), ct);
            if (hasArt)
            {
                writer.SetArtwork(pid, imageId);
            }

            _log.Information("Nano 5G: added '{Title}' (pid={Pid}, art={Art}) -> {Dest}", title, pid, hasArt, destFile);
            return new IPodImportResult((uint)(pid & 0xFFFFFFFF), $":iPod_Control:Music:{folder}:{fileName}", destFile, title, (ulong)pid);
        }
        finally
        {
            if (producedIsTemp)
            {
                try { File.Delete(produced); } catch { /* best-effort temp cleanup */ }
            }
        }
    }

    internal static async Task TranscodeToAlacAsync(string ffmpegPath, string input, string output, int sampleRate, int durationMs, Action<double>? onProgress, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(input);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0");          // first audio stream only
        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("alac");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add(sampleRate.ToString());   // cap to a rate the iPod can decode
        psi.ArgumentList.Add("-sample_fmt");
        psi.ArgumentList.Add("s16p");                  // 16-bit (5.5G ALAC ceiling)
        psi.ArgumentList.Add("-map_metadata");
        psi.ArgumentList.Add("0");
        // moov before mdat, like every iTunes-written file (see TranscodeToAacAsync).
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");

        _log.Information("Transcoding to ALAC: {Input} -> {Output}", input, output);
        await RunFfmpegAsync(psi, output, durationMs, onProgress, ct);
    }

    /// <summary>AAC 256 kbps in an .m4a wrapper - the lossy fallback for the devices that can't
    /// decode ALAC (iPod 1G/2G, Shuffle 1G/2G). Everything else gets <see cref="TranscodeToAlacAsync"/>.</summary>
    internal static async Task TranscodeToAacAsync(string ffmpegPath, string input, string output, int sampleRate, int durationMs, Action<double>? onProgress, CancellationToken ct, int kbps = DefaultAacKbps)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(input);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0");
        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("aac");
        psi.ArgumentList.Add("-b:a");
        psi.ArgumentList.Add(kbps + "k");
        // Vintage fixed-function decoders (Shuffle 2G's SigmaTel-era SoC) choke on encoder features
        // Apple's own AAC encoder never emits - disable PNS and intensity stereo so the stream looks
        // like what the firmware grew up on.
        psi.ArgumentList.Add("-aac_pns");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("-aac_is");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add(sampleRate.ToString());
        psi.ArgumentList.Add("-map_metadata");
        psi.ArgumentList.Add("0");
        // moov before mdat, like every iTunes-written file - hardware players stream the container
        // front-to-back and stutter (or worse) when the sample tables live at the end.
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");

        _log.Information("Transcoding to AAC at {Kbps} kbps: {Input} -> {Output}", kbps, input, output);
        await RunFfmpegAsync(psi, output, durationMs, onProgress, ct);
    }

    /// <summary>
    /// Runs ffmpeg with the output path appended, reporting real progress when asked: ffmpeg's
    /// <c>-progress pipe:1</c> stream carries <c>out_time_us</c> lines, and fraction = out_time over
    /// the source duration. (ffmpeg quirk: the <c>out_time_ms</c> key is ALSO microseconds.) Stdout
    /// is always drained so the pipe can't fill and deadlock the encode.
    /// </summary>
    private static async Task RunFfmpegAsync(ProcessStartInfo psi, string output, int durationMs, Action<double>? onProgress, CancellationToken ct)
    {
        psi.ArgumentList.Add("-nostats");
        psi.ArgumentList.Add("-progress");
        psi.ArgumentList.Add("pipe:1");
        psi.ArgumentList.Add(output);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        try
        {
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);

            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync(ct)) != null)
            {
                if (onProgress == null || durationMs <= 0)
                {
                    continue;   // draining only
                }
                if ((line.StartsWith("out_time_us=", StringComparison.Ordinal) || line.StartsWith("out_time_ms=", StringComparison.Ordinal))
                    && long.TryParse(line.AsSpan(line.IndexOf('=') + 1), out var us) && us > 0)
                {
                    onProgress(Math.Clamp(us / 1000.0 / durationMs, 0, 1));
                }
            }

            var stderr = await stderrTask;
            await proc.WaitForExitAsync(ct);
            if (proc.ExitCode != 0)
            {
                var tail = stderr.Length > 800 ? stderr[^800..] : stderr;
                throw new InvalidOperationException($"ffmpeg exited {proc.ExitCode}: {tail}");
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled mid-encode: kill ffmpeg and remove its partial output.
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            try { File.Delete(output); } catch { /* best effort */ }
            throw;
        }
    }

    private const int ErrorDiskFull = unchecked((int)0x80070070);
    private const int ErrorHandleDiskFull = unchecked((int)0x80070027);
    private const int PosixEnospc = 28;

    /// <summary>Whether <paramref name="ex"/> (or anything it wraps) is the device running out of room.</summary>
    public static bool IsDeviceFull(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is IOException && (ex.HResult == ErrorDiskFull || ex.HResult == ErrorHandleDiskFull || ex.HResult == PosixEnospc))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Chunked file copy with byte-accurate progress - the device write is the slow phase on
    /// USB-1.1-era iPods, and File.Copy gives no feedback at all. A cancelled copy deletes its torn
    /// destination before rethrowing: no half-files left on the device.</summary>
    internal static async Task CopyFileWithProgressAsync(string source, string dest, Action<double>? onProgress, CancellationToken ct)
    {
        try
        {
            const int BufSize = 1 << 20;
            await using var src = File.OpenRead(source);
            await using var dst = File.Create(dest);
            var buf = new byte[BufSize];
            long total = src.Length, done = 0;
            int read;
            while ((read = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, read), ct);
                done += read;
                if (total > 0)
                {
                    onProgress?.Invoke((double)done / total);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException || IsDeviceFull(ex))
        {
            // Cancelled, or the device ran out of room mid-copy: neither leaves a torn file behind.
            try { File.Delete(dest); } catch { /* best effort - the stream is closed by now */ }
            throw;
        }
    }

    /// <summary>
    /// Shared commit tail for every binary-iTunesDB mutation: normalizes + serializes
    /// <paramref name="doc"/>, applies the generation's integrity checksum (hash58 is keyed off the
    /// device FireWireGuid - without it Classic/Nano 3G+ show "0 songs"), re-parses the result and
    /// checks it against <paramref name="verify"/> (when given), backs the original up once
    /// (.orgzbak), and swaps the new bytes in atomically via a temp file. Returns the committed
    /// bytes so callers can log the size. Throws before any write when verification fails.
    /// </summary>
    internal static byte[] CommitDb(ITunesDbDocument doc, string dbPath, string mountPath, string? generation, string? fireWireGuid,
        Func<List<ITunesDbReader.ITunesTrack>, List<ITunesDbReader.ITunesPlaylist>, bool>? verify = null, string? failureMessage = null)
    {
        ITunesDbChunkTree.Normalize(doc.Root);
        var outBytes = ITunesDbChunkTree.Serialize(doc);

        if (IPodCapabilities.ChecksumFor(generation) == IPodChecksum.Hash58)
        {
            ITunesDbHash58.Apply(outBytes, fireWireGuid);
            _log.Information("Applied hash58 checksum (FireWireGuid keyed)");
        }

        // Sanity: the exact bytes we're about to commit must re-parse and pass the caller's check.
        if (verify is not null)
        {
            ITunesDbReader.ReadAll(outBytes, mountPath, out var tracks, out var playlists);
            if (!verify(tracks, playlists))
            {
                throw new InvalidDataException(failureMessage ?? "Re-parse of the new iTunesDB failed verification; aborting write.");
            }
        }

        var backup = dbPath + ".orgzbak";
        var hadBackup = File.Exists(backup);
        AtomicFile.WriteAllBytes(dbPath, outBytes, backup: WorthBackingUp(dbPath) ? backup : null);
        if (!hadBackup && File.Exists(backup))
        {
            _log.Information("Backed up original iTunesDB to {Backup}", backup);
        }
        return outBytes;
    }

    /// <summary>
    /// Whether the iTunesDB at <paramref name="dbPath"/> is worth a one-time backup before OrgZ first replaces it:
    /// it holds tracks, and they didn't come from this OrgZ library. An empty database protects nothing, and one
    /// set up here only ever held what OrgZ put there - backing that up left a copy on the iPod after every erase.
    /// </summary>
    internal static bool WorthBackingUp(string dbPath)
        => DatabaseHasTracks(dbPath) && !IPodSetup.IsOwnedByThisLibrary(Path.GetDirectoryName(dbPath)!);

    /// <summary>Whether the iTunesDB at <paramref name="dbPath"/> holds any tracks. One that can't be read counts as holding them.</summary>
    internal static bool DatabaseHasTracks(string dbPath)
    {
        if (!File.Exists(dbPath))
        {
            return false;
        }
        try
        {
            return Any(ITunesDbChunkTree.Parse(File.ReadAllBytes(dbPath)).Root);
        }
        catch
        {
            return true;
        }

        static bool Any(ITunesDbChunk chunk) => chunk.Magic == "mhit" || chunk.Children.Any(Any);
    }

    private static string RandomTrackName()
    {
        // iTunes-style 4 uppercase letters.
        Span<char> name = stackalloc char[4];
        for (int i = 0; i < name.Length; i++)
        {
            name[i] = (char)('A' + Random.Shared.Next(26));
        }
        return new string(name);
    }

    /// <summary>
    /// A destination path in <paramref name="destDir"/> proven not to collide with an existing
    /// file. RandomTrackName draws from only 26^4 names, so on a well-stocked device a plain
    /// File.Copy(overwrite:true) would eventually clobber another track's audio while the
    /// database still pointed at it - silent, unrecoverable track loss. We spin a fresh name
    /// until the slot is free; callers then copy WITHOUT overwrite.
    /// </summary>
    /// <summary>iTunes lays tracks out across iPod_Control/Music/F00-F49; the same fifty here.</summary>
    public const int MusicFolderCount = 50;

    /// <summary>
    /// The folder a new track goes in, chosen at random like iTunes does. One folder for everything
    /// worked until a library got big: FAT32 caps a directory at 65,534 entries, and every lookup in a
    /// folder of tens of thousands of files is slow on the device. Spreading keeps each folder small;
    /// the database records the full path, so where a track landed never matters afterwards.
    /// </summary>
    internal static string MusicFolderFor() => $"F{Random.Shared.Next(MusicFolderCount):00}";

    internal static string UniqueTrackPath(string destDir, string ext)
    {
        for (int attempt = 0; attempt < 1000; attempt++)
        {
            var candidate = Path.Combine(destDir, RandomTrackName() + ext);
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
        // 1000 straight collisions is astronomically unlikely; widen the namespace and move on.
        return Path.Combine(destDir, RandomTrackName() + "_" + Guid.NewGuid().ToString("N")[..6] + ext);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
