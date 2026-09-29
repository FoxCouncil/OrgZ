// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Text.Json;

namespace OrgZ.Models;

/// <summary>
/// What a given iPod syncs - the user's saved choices, persisted per device. A device with no
/// saved plan is "never configured" (the Sync gesture opens settings first); an empty-but-saved
/// plan is a deliberate "sync nothing", which is different.
/// </summary>
public sealed class SyncPlan
{
    /// <summary>
    /// All of the music: every track in the library, every playlist, and Favorites. The master
    /// switch - with it on, the finer choices below are ignored; with it off, they decide.
    /// </summary>
    public bool EntireLibrary { get; set; }

    public bool Podcasts { get; set; }
    public bool Audiobooks { get; set; }

    /// <summary>The Favorites pseudo-playlist - synced as a native device playlist named "Favorites".</summary>
    public bool Favorites { get; set; }

    /// <summary>Whether this plan syncs Favorites, once the Music master is taken into account.</summary>
    public bool SyncsFavorites => EntireLibrary || Favorites;

    /// <summary>Whether this plan syncs every playlist rather than a chosen few.</summary>
    public bool SyncsAllPlaylists => EntireLibrary || AllPlaylists;

    /// <summary>
    /// Sync every playlist in the library, resolved fresh on each sync. A saved list of ids can
    /// only ever name the playlists that existed when it was saved, so a plan set up with ten
    /// playlists silently ignored every playlist made afterwards. True is the default, including
    /// for plans saved before this existed; untick it to choose <see cref="PlaylistIds"/> instead.
    /// </summary>
    public bool AllPlaylists { get; set; } = true;

    /// <summary>Library playlist ids to sync when <see cref="AllPlaylists"/> is off (each becomes
    /// or refreshes a native device playlist).</summary>
    public List<int> PlaylistIds { get; set; } = [];

    /// <summary>
    /// Convert tracks to AAC at this many kilobits per second on the way to the device, so an 8 GB iPod holds
    /// roughly four times as much music. Null (the default) keeps the quality the library has: lossless files
    /// stay lossless. A track already at or below the chosen rate is copied rather than re-encoded.
    /// </summary>
    public int? ConvertToAacKbps { get; set; }

    /// <summary>The bit rates offered, in kilobits per second.</summary>
    public static readonly int[] AacBitRates = [128, 192, 256];

    /// <summary>
    /// True = auto-sync (mirror): the device is made to MATCH this plan - selected items are added
    /// AND anything on the device that's no longer selected is removed, like iTunes' automatic sync.
    /// False = manually manage: add-only, never removes. False is the safe default and the value old
    /// saved plans deserialize to, so an existing device is never surprised by a removal. Per-device,
    /// mirroring iTunes' per-iPod "Manually manage music" choice.
    /// </summary>
    public bool Automatic { get; set; }

    public bool SyncsAnything => EntireLibrary || Podcasts || Audiobooks || Favorites || AllPlaylists || PlaylistIds.Count > 0;
}

/// <summary>
/// Persists each iPod's <see cref="SyncPlan"/> in app settings, keyed by the device's most stable
/// identity (FireWire GUID, else serial, else mount path). Host-side on purpose - a plan references
/// this library's playlist ids, which don't travel with the iPod.
/// </summary>
public static class SyncPlanStore
{
    private const string SettingsKey = "OrgZ.SyncPlans";

    /// <summary>The stable key for a device; empty only when it has no identity at all (won't persist).</summary>
    public static string KeyFor(ConnectedDevice device)
    {
        if (!string.IsNullOrWhiteSpace(device.FireWireGuid)) { return "guid:" + device.FireWireGuid; }
        if (!string.IsNullOrWhiteSpace(device.Serial)) { return "serial:" + device.Serial; }
        return "mount:" + device.MountPath;
    }

    /// <summary>The saved plan, or null when this device has never been configured.</summary>
    public static SyncPlan? Load(ConnectedDevice device)
        => LoadAll().GetValueOrDefault(KeyFor(device));

    public static void Save(ConnectedDevice device, SyncPlan plan)
    {
        var all = LoadAll();
        all[KeyFor(device)] = plan;
        Settings.Set(SettingsKey, all);
        Settings.Save();
    }

    private static Dictionary<string, SyncPlan> LoadAll()
    {
        try
        {
            return Settings.Get<Dictionary<string, SyncPlan>>(SettingsKey, [])
                ?? new Dictionary<string, SyncPlan>();
        }
        catch (JsonException ex)
        {
            // Defaults are the recovery, but a user's mirror/exclude choices just vanished -
            // that must be diagnosable from the log.
            Services.Logging.For("SyncPlan").Warning(ex, "Persisted sync plans unreadable - starting with defaults");
            return [];
        }
    }
}
