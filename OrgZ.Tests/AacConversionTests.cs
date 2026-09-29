// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Models;
using OrgZ.Services;
using OrgZ.ViewModels;

namespace OrgZ.Tests;

/// <summary>
/// Converting tracks to AAC on the way to a device, so an 8 GB iPod holds several times as much music, and the
/// rule for which tracks are left alone: one already at or below the chosen rate is copied, not re-encoded.
/// </summary>
public class AacConversionTests
{
    private static string Write(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"orgz-aac-{Guid.NewGuid():N}{extension}");
        File.WriteAllBytes(path, new byte[64]);   // unreadable by TagLib on purpose - see the last test
        return path;
    }

    [Fact]
    public void Off_by_default_nothing_is_converted()
    {
        Assert.Null(new SyncPlan().ConvertToAacKbps);
        Assert.False(IPodTrackImporter.ShrinksToAac("song.flac", ".flac", null));
        Assert.False(IPodTrackImporter.ShrinksToAac("song.mp3", ".mp3", null));
    }

    [Fact]
    public void Lossless_and_incompatible_formats_are_converted()
    {
        Assert.True(IPodTrackImporter.ShrinksToAac("song.flac", ".flac", 256));
        Assert.True(IPodTrackImporter.ShrinksToAac("song.wav", ".wav", 192));
        Assert.True(IPodTrackImporter.ShrinksToAac("song.ogg", ".ogg", 128));
    }

    [Fact]
    public void An_unreadable_file_is_converted_rather_than_copied_blind()
    {
        var path = Write(".mp3");
        try
        {
            Assert.True(IPodTrackImporter.ShrinksToAac(path, ".mp3", 256));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void The_offered_rates_are_the_ones_the_dialog_shows()
    {
        Assert.Equal([128, 192, 256], SyncPlan.AacBitRates);
        Assert.Contains(OrgZ.Views.SyncSettingsDialog.DefaultAacBitRate, SyncPlan.AacBitRates);
    }

    [Fact]
    public void A_playlist_just_synced_replaces_the_one_read_off_the_device()
    {
        // The device's own copy is keyed by its id there; the one a sync writes is keyed by name. Matching on
        // the key alone listed "Extended Look" twice in the sidebar.
        var onDevice = new List<DevicePlaylist>
        {
            new() { Name = "Extended Look", Key = "MHYP:42", TrackIds = ["a"] },
            new() { Name = "Road Trip", Key = "MHYP:43", TrackIds = ["b"] },
        };
        var justSynced = new DevicePlaylist { Name = "extended look", Key = "Extended Look", TrackIds = ["a", "c"] };

        var result = MainWindowViewModel.WithPlaylist(onDevice, justSynced);

        Assert.Equal(["Road Trip", "extended look"], result.Select(p => p.Name).ToArray());
        Assert.Equal(["a", "c"], Assert.Single(result, p => p.Name == "extended look").TrackIds);
    }

    [Fact]
    public void Syncing_a_new_playlist_adds_it_without_touching_the_others()
    {
        var onDevice = new List<DevicePlaylist> { new() { Name = "Road Trip", Key = "MHYP:43", TrackIds = ["b"] } };

        var result = MainWindowViewModel.WithPlaylist(onDevice, new DevicePlaylist { Name = "New", Key = "New", TrackIds = [] });

        Assert.Equal(["Road Trip", "New"], result.Select(p => p.Name).ToArray());
    }
}
