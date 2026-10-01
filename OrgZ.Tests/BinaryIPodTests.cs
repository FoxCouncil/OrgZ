// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Models;
using OrgZ.Services;

namespace OrgZ.Tests;

/// <summary>
/// End-to-end CRUD for the binary-iTunesDB tier through the <see cref="IPodDevice"/> interface - every
/// pre-Nano-5G stock iPod (1st-gen FireWire → Classic). Builds a real iTunesDB in a temp mount with
/// <see cref="ITunesDbWriter.CreateEmpty"/> + <see cref="ITunesDbWriter.AddTrack"/>, then drives
/// Read → CreatePlaylist → Remove → Erase through the interface. Uses generation "1G" (no checksum) so
/// no hash58 signing is needed - CI-safe, no fixture, no hardware.
/// </summary>
public class BinaryIPodTests
{
    [Fact]
    public async Task Read_create_playlist_remove_and_erase_through_the_interface()
    {
        var mount = Path.Combine(Path.GetTempPath(), "orgz-bin-" + Guid.NewGuid().ToString("N"));
        var iTunesDir = Path.Combine(mount, "iPod_Control", "iTunes");
        var musicF00 = Path.Combine(mount, "iPod_Control", "Music", "F00");
        Directory.CreateDirectory(iTunesDir);
        Directory.CreateDirectory(musicF00);
        var dbPath = Path.Combine(iTunesDir, "iTunesDB");
        try
        {
            // Build a real binary iTunesDB with two tracks, plus their on-device audio files.
            var doc = ITunesDbWriter.CreateEmpty();
            ITunesDbWriter.AddTrack(doc, Track(1));
            ITunesDbWriter.AddTrack(doc, Track(2));
            ITunesDbChunkTree.Normalize(doc.Root);
            File.WriteAllBytes(dbPath, ITunesDbChunkTree.Serialize(doc));
            File.WriteAllBytes(Path.Combine(musicF00, "T1.m4a"), new byte[100]);
            File.WriteAllBytes(Path.Combine(musicF00, "T2.m4a"), new byte[100]);

            var device = new ConnectedDevice { MountPath = mount, DeviceType = DeviceType.StockIPod, IpodGeneration = "1G", Name = "iPod 1G" };
            var ipod = new BinaryIPod(device);

            // ── READ ──────────────────────────────────────────────────────────────────
            var lib = await ipod.ReadLibraryAsync();
            Assert.Equal(2, lib.Tracks.Count);
            var t1 = lib.Tracks.Single(t => t.Title == "Track 1");
            Assert.EndsWith(Path.Combine("F00", "T1.m4a"), t1.FilePath);

            // ── CREATE PLAYLIST ──────────────────────────────────────────────────────
            await ipod.CreatePlaylistAsync("Bin PL", [.. lib.Tracks]);
            ITunesDbReader.ReadAll(dbPath, mount, out _, out var playlists);
            Assert.Contains(playlists, p => p.Name == "Bin PL");

            // ── DELETE ───────────────────────────────────────────────────────────────
            await ipod.RemoveTrackAsync(t1);
            ITunesDbReader.ReadAll(dbPath, mount, out var afterRemove, out _);
            Assert.Single(afterRemove);                               // one track left
            Assert.False(File.Exists(Path.Combine(musicF00, "T1.m4a"))); // its audio deleted

            // ── ERASE (the reset that previously threw NotImplemented on this tier) ───
            int removed = await ipod.EraseAsync();
            Assert.True(removed >= 1);
            ITunesDbReader.ReadAll(dbPath, mount, out var afterErase, out _);
            Assert.Empty(afterErase);                                 // library empty
            Assert.Empty(Directory.GetFiles(Path.Combine(mount, "iPod_Control", "Music"), "*", SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(mount, recursive: true);
        }
    }

    [Fact]
    public async Task Batch_write_defers_everything_to_one_commit_on_dispose()
    {
        var mount = Path.Combine(Path.GetTempPath(), "orgz-binbatch-" + Guid.NewGuid().ToString("N"));
        var iTunesDir = Path.Combine(mount, "iPod_Control", "iTunes");
        var musicF00 = Path.Combine(mount, "iPod_Control", "Music", "F00");
        Directory.CreateDirectory(iTunesDir);
        Directory.CreateDirectory(musicF00);
        var dbPath = Path.Combine(iTunesDir, "iTunesDB");
        try
        {
            var doc = ITunesDbWriter.CreateEmpty();
            ITunesDbWriter.AddTrack(doc, Track(1));
            ITunesDbWriter.AddTrack(doc, Track(2));
            ITunesDbChunkTree.Normalize(doc.Root);
            File.WriteAllBytes(dbPath, ITunesDbChunkTree.Serialize(doc));
            File.WriteAllBytes(Path.Combine(musicF00, "T1.m4a"), new byte[100]);
            File.WriteAllBytes(Path.Combine(musicF00, "T2.m4a"), new byte[100]);

            var device = new ConnectedDevice { MountPath = mount, DeviceType = DeviceType.StockIPod, IpodGeneration = "1G", Name = "iPod 1G" };
            var ipod = new BinaryIPod(device);
            var lib = await ipod.ReadLibraryAsync();
            var t1 = lib.Tracks.Single(t => t.Title == "Track 1");

            var before = File.ReadAllBytes(dbPath);
            using (ipod.BeginBatchWrite())
            {
                await ipod.CreatePlaylistAsync("Batched PL", [.. lib.Tracks]);
                await ipod.RemoveTrackAsync(t1);

                // Nothing may reach the disk mid-batch: the database is untouched and
                // the removed track's audio still exists (its delete is deferred so a
                // failed commit can't leave the db pointing at missing audio).
                Assert.Equal(before, File.ReadAllBytes(dbPath));
                Assert.True(File.Exists(Path.Combine(musicF00, "T1.m4a")));
            }

            // One commit carried everything: playlist present, track gone (db + audio).
            ITunesDbReader.ReadAll(dbPath, mount, out var tracks, out var playlists);
            Assert.Single(tracks);
            Assert.DoesNotContain(tracks, t => t.Title == "Track 1");
            Assert.Contains(playlists, p => p.Name == "Batched PL");
            Assert.False(File.Exists(Path.Combine(musicF00, "T1.m4a")));

            // The scope is reopenable once closed.
            using (ipod.BeginBatchWrite())
            {
            }
        }
        finally
        {
            Directory.Delete(mount, recursive: true);
        }
    }

    [Fact]
    public async Task A_checkpoint_writes_what_the_batch_holds_and_keeps_it_open()
    {
        // A whole-library sync ran nine minutes inside one batch, the app closed, and none of it reached
        // the database. A checkpoint writes the batch so far; the batch keeps going and the final commit
        // writes the rest.
        var mount = Path.Combine(Path.GetTempPath(), "orgz-bincheck-" + Guid.NewGuid().ToString("N"));
        var iTunesDir = Path.Combine(mount, "iPod_Control", "iTunes");
        var musicF00 = Path.Combine(mount, "iPod_Control", "Music", "F00");
        Directory.CreateDirectory(iTunesDir);
        Directory.CreateDirectory(musicF00);
        var dbPath = Path.Combine(iTunesDir, "iTunesDB");
        try
        {
            var doc = ITunesDbWriter.CreateEmpty();
            ITunesDbWriter.AddTrack(doc, Track(1));
            ITunesDbWriter.AddTrack(doc, Track(2));
            ITunesDbChunkTree.Normalize(doc.Root);
            File.WriteAllBytes(dbPath, ITunesDbChunkTree.Serialize(doc));
            File.WriteAllBytes(Path.Combine(musicF00, "T1.m4a"), new byte[100]);
            File.WriteAllBytes(Path.Combine(musicF00, "T2.m4a"), new byte[100]);

            var ipod = new BinaryIPod(new ConnectedDevice { MountPath = mount, DeviceType = DeviceType.StockIPod, IpodGeneration = "1G", Name = "iPod 1G" });
            var lib = await ipod.ReadLibraryAsync();
            var t1 = lib.Tracks.Single(t => t.Title == "Track 1");

            using (ipod.BeginBatchWrite())
            {
                var batch = IPodTrackImporter.ActiveBatch(mount)!;
                await ipod.CreatePlaylistAsync("Before", [.. lib.Tracks]);

                Assert.True(batch.Checkpoint());

                // On disk now, mid-batch - an interruption from here on can't lose it.
                ITunesDbReader.ReadAll(dbPath, mount, out _, out var written);
                Assert.Contains(written, p => p.Name == "Before");
                Assert.Same(batch, IPodTrackImporter.ActiveBatch(mount));

                // The batch carries on: more changes, still deferred until the next write.
                await ipod.CreatePlaylistAsync("After", [.. lib.Tracks]);
                await ipod.RemoveTrackAsync(t1);
                ITunesDbReader.ReadAll(dbPath, mount, out var midTracks, out var midPlaylists);
                Assert.DoesNotContain(midPlaylists, p => p.Name == "After");
                Assert.Equal(2, midTracks.Count);
                Assert.True(File.Exists(Path.Combine(musicF00, "T1.m4a")));
            }

            ITunesDbReader.ReadAll(dbPath, mount, out var tracks, out var playlists);
            Assert.Contains(playlists, p => p.Name == "Before");
            Assert.Contains(playlists, p => p.Name == "After");
            Assert.Single(tracks);
            Assert.False(File.Exists(Path.Combine(musicF00, "T1.m4a")));
        }
        finally
        {
            Directory.Delete(mount, recursive: true);
        }
    }

    [Fact]
    public async Task A_batch_checkpoints_on_its_own_once_the_interval_has_passed()
    {
        var mount = Path.Combine(Path.GetTempPath(), "orgz-binauto-" + Guid.NewGuid().ToString("N"));
        var iTunesDir = Path.Combine(mount, "iPod_Control", "iTunes");
        Directory.CreateDirectory(iTunesDir);
        Directory.CreateDirectory(Path.Combine(mount, "iPod_Control", "Music", "F00"));
        var dbPath = Path.Combine(iTunesDir, "iTunesDB");
        var interval = IPodTrackImporter.BinaryBatch.CheckpointInterval;
        try
        {
            var doc = ITunesDbWriter.CreateEmpty();
            ITunesDbWriter.AddTrack(doc, Track(1));
            ITunesDbChunkTree.Normalize(doc.Root);
            File.WriteAllBytes(dbPath, ITunesDbChunkTree.Serialize(doc));

            var ipod = new BinaryIPod(new ConnectedDevice { MountPath = mount, DeviceType = DeviceType.StockIPod, IpodGeneration = "1G", Name = "iPod 1G" });
            var lib = await ipod.ReadLibraryAsync();

            using (ipod.BeginBatchWrite())
            {
                var batch = IPodTrackImporter.ActiveBatch(mount)!;
                await ipod.CreatePlaylistAsync("Held", [.. lib.Tracks]);

                // Inside the interval nothing is written.
                IPodTrackImporter.BinaryBatch.CheckpointInterval = TimeSpan.FromHours(1);
                batch.MaybeCheckpoint();
                ITunesDbReader.ReadAll(dbPath, mount, out _, out var held);
                Assert.DoesNotContain(held, p => p.Name == "Held");

                // Once it has passed, the next chance writes.
                IPodTrackImporter.BinaryBatch.CheckpointInterval = TimeSpan.Zero;
                batch.MaybeCheckpoint();
                ITunesDbReader.ReadAll(dbPath, mount, out _, out var written);
                Assert.Contains(written, p => p.Name == "Held");
            }
        }
        finally
        {
            IPodTrackImporter.BinaryBatch.CheckpointInterval = interval;
            Directory.Delete(mount, recursive: true);
        }
    }

    [Fact]
    public void A_second_batch_on_the_same_mount_joins_the_first()
    {
        // Refusing used to be the contract, but a device plan (outer batch) runs legs that each
        // open their own scope - the refusal made every plan leg on a binary iPod fail instantly.
        // Now an inner open joins the ambient batch and only the outermost dispose closes it.
        var mount = Path.Combine(Path.GetTempPath(), "orgz-binbatch2-" + Guid.NewGuid().ToString("N"));
        using (var open = IPodTrackImporter.BeginBinaryBatch(mount, null, null))
        {
            var ambient = IPodTrackImporter.ActiveBatch(mount);
            using (IPodTrackImporter.BeginBinaryBatch(mount, null, null))
            {
                Assert.Same(ambient, IPodTrackImporter.ActiveBatch(mount));
            }
            Assert.Same(ambient, IPodTrackImporter.ActiveBatch(mount));
        }
        Assert.Null(IPodTrackImporter.ActiveBatch(mount));
    }

    private static NewTrack Track(uint id) => new()
    {
        TrackId = id,
        IpodPath = $":iPod_Control:Music:F00:T{id}.m4a",
        Title = $"Track {id}",
        Artist = "Artist",
        Album = "Album",
        Genre = "Genre",
        Year = 2024,
        TrackNumber = (int)id,
        FileSize = 100 + id,
        LengthMs = 200_000,
        Bitrate = 256,
        SampleRate = 44100,
        DateAddedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        Dbid = 0x1000UL + id,
    };
}
