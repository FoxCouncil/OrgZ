// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ;

/// <summary>
/// The values the Settings window shows and stores, read from and written to
/// <see cref="Settings"/> in one place. The window maps these to its controls and holds no
/// key name or default of its own.
/// </summary>
internal sealed record Preferences
{
    /// <summary>The stored buffer sizes, in the order of the list in the window.</summary>
    internal static readonly string[] BufferSizes = ["Small", "Medium", "Large", "Extra Large"];

    /// <summary>The stored data-disc formats, in the order of the list in the window.</summary>
    internal static readonly string[] BurnDataFormats = ["original", "mp3", "aac", "alac", "flac", "wav"];

    /// <summary>The stored bit rates for a converted data disc, in the order of the list in the window.</summary>
    internal static readonly int[] BurnLossyQualities = [128, 192, 256, 320];

    internal static readonly string[] PodcastCheckIntervals = ["hour", "day", "week", "manual"];

    internal static readonly string[] PodcastNewEpisodeActions = ["all", "recent", "none"];

    internal static readonly string[] PodcastKeepPolicies = ["all", "unplayed", "last1", "last2", "last5", "last10"];

    /// <summary>The share name used when the box is empty.</summary>
    internal static string DefaultShareName => $"{Environment.MachineName} Library";

    // General
    public bool MinimizeToTray { get; init; }
    public bool RememberLastTrack { get; init; }
    public bool BadFormatShowInSidebar { get; init; }
    public bool BadFormatNoTitle { get; init; }
    public bool BadFormatNoArtist { get; init; }
    public bool BadFormatNoYear { get; init; }
    public bool BadFormatNoAlbumArt { get; init; }
    public bool BadFormatLossyFormats { get; init; }

    // Playback
    public string StreamingBufferSize { get; init; } = "Medium";

    /// <summary>How shuffle orders the queue when it is on. Not the transport's on/off switch.</summary>
    public ShuffleBy ShuffleBy { get; init; }
    public bool AutoAdvance { get; init; }
    public bool NormalizeVolume { get; init; }
    public MiniPlayerMode MiniPlayerMode { get; init; }

    // Burning
    public double BurnAudioGapSeconds { get; init; }
    public bool BurnCdText { get; init; }
    public string BurnDataFormat { get; init; } = "original";
    public int BurnLossyQualityKbps { get; init; }

    // Services
    public bool SharingEnabled { get; init; }
    public string SharingName { get; init; } = string.Empty;
    public bool KeepAliveIPodSync { get; init; }
    public bool KeepAliveSharing { get; init; }

    // Podcasts
    public string PodcastCheckInterval { get; init; } = "day";
    public string PodcastNewEpisodeAction { get; init; } = "recent";
    public string PodcastKeep { get; init; } = "all";

    public static Preferences Load() => new()
    {
        MinimizeToTray = Settings.Get("OrgZ.MinimizeToTray", false),
        RememberLastTrack = Settings.Get("OrgZ.RememberLastTrack", false),
        BadFormatShowInSidebar = Settings.Get("OrgZ.BadFormat.ShowInSidebar", false),
        BadFormatNoTitle = Settings.Get("OrgZ.BadFormat.NoTitle", true),
        BadFormatNoArtist = Settings.Get("OrgZ.BadFormat.NoArtist", true),
        BadFormatNoYear = Settings.Get("OrgZ.BadFormat.NoYear", true),
        BadFormatNoAlbumArt = Settings.Get("OrgZ.BadFormat.NoAlbumArt", true),
        BadFormatLossyFormats = Settings.Get("OrgZ.BadFormat.LossyFormats", true),

        StreamingBufferSize = Settings.Get("OrgZ.StreamingBufferSize", "Medium"),
        ShuffleBy = Settings.Get("OrgZ.ShuffleBy", ShuffleBy.Song),
        AutoAdvance = Settings.Get("OrgZ.AutoAdvance", true),
        NormalizeVolume = Settings.Get("OrgZ.NormalizeVolume", false),
        MiniPlayerMode = LoadMiniPlayerMode(),

        BurnAudioGapSeconds = Math.Clamp(Settings.Get("OrgZ.Burn.AudioGapSeconds", 2.0), 0.0, 5.0),
        BurnCdText = Settings.Get("OrgZ.Burn.CdText", true),
        BurnDataFormat = Settings.Get("OrgZ.Burn.DataFormat", "original"),
        BurnLossyQualityKbps = Settings.Get("OrgZ.Burn.LossyQualityKbps", 256),

        SharingEnabled = Settings.Get("OrgZ.Services.Sharing.Enabled", false),
        SharingName = Settings.Get("OrgZ.Services.Sharing.Name", DefaultShareName),
        KeepAliveIPodSync = Settings.Get("OrgZ.Services.KeepAlive.IPodSync", false),
        KeepAliveSharing = Settings.Get("OrgZ.Services.KeepAlive.Sharing", false),

        PodcastCheckInterval = Settings.Get("OrgZ.Podcasts.CheckInterval", "day"),
        PodcastNewEpisodeAction = Settings.Get("OrgZ.Podcasts.NewEpisodeAction", "recent"),
        PodcastKeep = Settings.Get("OrgZ.Podcasts.Keep", "all"),
    };

    /// <summary>Stores every value and writes the settings file.</summary>
    public void Save()
    {
        Settings.Set("OrgZ.MinimizeToTray", MinimizeToTray);
        Settings.Set("OrgZ.RememberLastTrack", RememberLastTrack);
        Settings.Set("OrgZ.BadFormat.ShowInSidebar", BadFormatShowInSidebar);
        Settings.Set("OrgZ.BadFormat.NoTitle", BadFormatNoTitle);
        Settings.Set("OrgZ.BadFormat.NoArtist", BadFormatNoArtist);
        Settings.Set("OrgZ.BadFormat.NoYear", BadFormatNoYear);
        Settings.Set("OrgZ.BadFormat.NoAlbumArt", BadFormatNoAlbumArt);
        Settings.Set("OrgZ.BadFormat.LossyFormats", BadFormatLossyFormats);

        Settings.Set("OrgZ.StreamingBufferSize", StreamingBufferSize);
        Settings.Set("OrgZ.ShuffleBy", ShuffleBy);
        Settings.Set("OrgZ.AutoAdvance", AutoAdvance);
        Settings.Set("OrgZ.NormalizeVolume", NormalizeVolume);
        Settings.Set(MiniPlayerModeKey, MiniPlayerMode.ToString());

        Settings.Set("OrgZ.Burn.AudioGapSeconds", BurnAudioGapSeconds);
        Settings.Set("OrgZ.Burn.CdText", BurnCdText);
        Settings.Set("OrgZ.Burn.DataFormat", BurnDataFormat);
        Settings.Set("OrgZ.Burn.LossyQualityKbps", BurnLossyQualityKbps);

        SetSharing(SharingEnabled, SharingName);
        Settings.Set("OrgZ.Services.KeepAlive.IPodSync", KeepAliveIPodSync);
        Settings.Set("OrgZ.Services.KeepAlive.Sharing", KeepAliveSharing);

        Settings.Set("OrgZ.Podcasts.CheckInterval", PodcastCheckInterval);
        Settings.Set("OrgZ.Podcasts.NewEpisodeAction", PodcastNewEpisodeAction);
        Settings.Set("OrgZ.Podcasts.Keep", PodcastKeep);

        Settings.Save();
    }

    /// <summary>Removes every stored value, also the ones this window does not show, and writes the settings file.</summary>
    internal static void Reset()
    {
        Settings.Clear();
        Settings.Save();
    }

    /// <summary>The name a share gets from what is in the name box: trimmed, or the default for an empty box.</summary>
    internal static string ShareNameFrom(string? typed) => string.IsNullOrWhiteSpace(typed) ? DefaultShareName : typed.Trim();

    /// <summary>
    /// Records the share state without a file write. A share is a live network state, not a
    /// pending edit, so the caller that changed it saves at once.
    /// </summary>
    internal static void SetSharing(bool enabled, string name)
    {
        Settings.Set("OrgZ.Services.Sharing.Enabled", enabled);
        Settings.Set("OrgZ.Services.Sharing.Name", name);
    }

    private const string MiniPlayerModeKey = "OrgZ.MiniPlayer.Mode";

    internal static MiniPlayerMode LoadMiniPlayerMode()
    {
        var raw = Settings.Get(MiniPlayerModeKey, nameof(MiniPlayerMode.Replace));
        return Enum.TryParse<MiniPlayerMode>(raw, ignoreCase: true, out var mode)
            ? mode
            : MiniPlayerMode.Replace;
    }

    internal static void SaveMiniPlayerMode(MiniPlayerMode mode)
    {
        Settings.Set(MiniPlayerModeKey, mode.ToString());
        Settings.Save();
    }

    /// <summary>Changes the music folder of the app and records it. No file write: Save follows.</summary>
    internal static void SetLibraryFolder(string folder)
    {
        App.FolderPath = folder;
        Settings.Set("OrgZ.FolderPath", folder);
    }

    /// <summary>The stored value for an entry of a list of the window, or the fallback when no entry is selected.</summary>
    internal static T ValueAt<T>(T[] options, int index, T fallback) => index >= 0 && index < options.Length ? options[index] : fallback;

    /// <summary>
    /// The place of a stored value in a list of the window. A value that is not in the list
    /// (a hand-edited file, a value from a newer version) shows as the default entry.
    /// </summary>
    internal static int IndexIn<T>(T[] options, T value, int fallback)
    {
        var index = Array.IndexOf(options, value);
        return index >= 0 ? index : fallback;
    }
}
