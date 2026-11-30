// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Globalization;

namespace OrgZ.Services.Podcast;

public enum PodcastCheckInterval { Hour, Day, Week, Manual }

public enum PodcastNewEpisodeAction { All, Recent, None }

public enum PodcastKeepPolicy { All, Unplayed, Last1, Last2, Last5, Last10 }

/// <summary>
/// Typed accessor over the raw <c>OrgZ.Podcasts.*</c> settings keys the Settings dialog
/// writes, plus the derived scheduling helpers and the on-disk download location. This is
/// the single place the rest of the app reads the global podcast rules from - the dialog
/// owns writing them, everything else reads them here.
/// </summary>
public static class PodcastSettings
{
    public static PodcastCheckInterval CheckInterval => Settings.Get("OrgZ.Podcasts.CheckInterval", "day") switch
    {
        "hour"   => PodcastCheckInterval.Hour,
        "week"   => PodcastCheckInterval.Week,
        "manual" => PodcastCheckInterval.Manual,
        _        => PodcastCheckInterval.Day,
    };

    public static PodcastNewEpisodeAction NewEpisodeAction => Settings.Get("OrgZ.Podcasts.NewEpisodeAction", "recent") switch
    {
        "all"  => PodcastNewEpisodeAction.All,
        "none" => PodcastNewEpisodeAction.None,
        _      => PodcastNewEpisodeAction.Recent,
    };

    public static PodcastKeepPolicy Keep => Settings.Get("OrgZ.Podcasts.Keep", "all") switch
    {
        "unplayed" => PodcastKeepPolicy.Unplayed,
        "last1"    => PodcastKeepPolicy.Last1,
        "last2"    => PodcastKeepPolicy.Last2,
        "last5"    => PodcastKeepPolicy.Last5,
        "last10"   => PodcastKeepPolicy.Last10,
        _          => PodcastKeepPolicy.All,
    };

    /// <summary>Number of most-recent episodes a "last N" keep policy retains, else null.</summary>
    public static int? KeepCount(PodcastKeepPolicy keep) => keep switch
    {
        PodcastKeepPolicy.Last1  => 1,
        PodcastKeepPolicy.Last2  => 2,
        PodcastKeepPolicy.Last5  => 5,
        PodcastKeepPolicy.Last10 => 10,
        _                        => null,
    };

    // -- Per-feed overrides ------------------------------------------------------------
    // A subscription can override the new-episode action and the keep policy from its own
    // page. Stored as a tag under OrgZ.Podcasts.Feed.{feedId}.{leaf}; empty string means
    // "use the global default". The combo index 0 always maps to that empty/default tag.

    private static readonly string[] ActionTags = ["", "all", "recent", "none"];
    private static readonly string[] KeepTags   = ["", "all", "unplayed", "last1", "last2", "last5", "last10"];

    private static string FeedKey(long feedId, string leaf) => $"OrgZ.Podcasts.Feed.{feedId}.{leaf}";

    /// <summary>Effective new-episode action for a feed: its override, else the global default.</summary>
    public static PodcastNewEpisodeAction NewEpisodeActionFor(long feedId) =>
        Settings.Get(FeedKey(feedId, "NewEpisodeAction"), "") switch
        {
            "all"    => PodcastNewEpisodeAction.All,
            "recent" => PodcastNewEpisodeAction.Recent,
            "none"   => PodcastNewEpisodeAction.None,
            _        => NewEpisodeAction,
        };

    /// <summary>Effective keep policy for a feed: its override, else the global default.</summary>
    public static PodcastKeepPolicy KeepFor(long feedId) =>
        Settings.Get(FeedKey(feedId, "Keep"), "") switch
        {
            "all"      => PodcastKeepPolicy.All,
            "unplayed" => PodcastKeepPolicy.Unplayed,
            "last1"    => PodcastKeepPolicy.Last1,
            "last2"    => PodcastKeepPolicy.Last2,
            "last5"    => PodcastKeepPolicy.Last5,
            "last10"   => PodcastKeepPolicy.Last10,
            _          => Keep,
        };

    public static int FeedActionIndex(long feedId)
    {
        var i = Array.IndexOf(ActionTags, Settings.Get(FeedKey(feedId, "NewEpisodeAction"), ""));
        return i < 0 ? 0 : i;
    }

    public static int FeedKeepIndex(long feedId)
    {
        var i = Array.IndexOf(KeepTags, Settings.Get(FeedKey(feedId, "Keep"), ""));
        return i < 0 ? 0 : i;
    }

    public static void SetFeedActionIndex(long feedId, int index)
    {
        Settings.Set(FeedKey(feedId, "NewEpisodeAction"), index > 0 && index < ActionTags.Length ? ActionTags[index] : "");
        Settings.Save();
    }

    public static void SetFeedKeepIndex(long feedId, int index)
    {
        Settings.Set(FeedKey(feedId, "Keep"), index > 0 && index < KeepTags.Length ? KeepTags[index] : "");
        Settings.Save();
    }

    /// <summary>Refresh cadence, or null when the user picked "Manually".</summary>
    public static TimeSpan? Interval => CheckInterval switch
    {
        PodcastCheckInterval.Hour => TimeSpan.FromHours(1),
        PodcastCheckInterval.Day  => TimeSpan.FromDays(1),
        PodcastCheckInterval.Week => TimeSpan.FromDays(7),
        _                         => null,
    };

    /// <summary>UTC timestamp of the last completed refresh, or null if never checked.</summary>
    public static DateTime? LastCheck
    {
        get
        {
            var raw = Settings.Get("OrgZ.Podcasts.LastCheck", "");
            return DateTime.TryParse(raw, null, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed.ToUniversalTime()
                : null;
        }
    }

    /// <summary>
    /// The line under the check-interval list of the Settings window, for the interval the
    /// list shows now (which is not yet stored).
    /// </summary>
    internal static string DescribeNextCheck(string intervalTag, DateTime now)
    {
        if (intervalTag == "manual")
        {
            return "Episodes are only fetched when you click Refresh.";
        }

        var lastCheckRaw = Settings.Get("OrgZ.Podcasts.LastCheck", "");
        var lastCheck = DateTime.TryParse(lastCheckRaw, null, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : DateTime.MinValue;

        var span = intervalTag switch
        {
            "hour" => TimeSpan.FromHours(1),
            "day"  => TimeSpan.FromDays(1),
            "week" => TimeSpan.FromDays(7),
            _      => TimeSpan.FromDays(1),
        };

        var next = lastCheck == DateTime.MinValue ? now : (lastCheck + span).ToLocalTime();
        return $"Next check: {next:dddd, MMMM d, h:mm tt}";
    }

    /// <summary>Next scheduled check (local time), or null under the "Manually" policy.</summary>
    public static DateTime? NextCheck =>
        Interval is { } iv ? (LastCheck ?? DateTime.UtcNow).Add(iv).ToLocalTime() : null;

    /// <summary>True when a non-manual interval has elapsed since the last check.</summary>
    public static bool IsDueForCheck =>
        Interval is { } iv && (LastCheck is not { } last || DateTime.UtcNow - last >= iv);

    public static void MarkChecked()
    {
        Settings.Set("OrgZ.Podcasts.LastCheck", DateTime.UtcNow.ToString("O"));
        Settings.Save();
    }

    /// <summary>
    /// Retention is housekeeping, not a fetch - it runs even under the Manual check policy,
    /// on its own daily cadence tracked separately from LastCheck. A Manual user's Keep
    /// policy applies without OrgZ ever hitting the network for them.
    /// </summary>
    public static bool IsRetentionDue
    {
        get
        {
            var raw = Settings.Get("OrgZ.Podcasts.LastRetention", "");
            return !DateTime.TryParse(raw, null, DateTimeStyles.RoundtripKind, out var last)
                || DateTime.UtcNow - last.ToUniversalTime() >= TimeSpan.FromDays(1);
        }
    }

    public static void MarkRetentionApplied()
    {
        Settings.Set("OrgZ.Podcasts.LastRetention", DateTime.UtcNow.ToString("O"));
        Settings.Save();
    }

    /// <summary>The <c>{libraryRoot}/.podcasts</c> download root, or null if the root is unset.</summary>
    public static string? DownloadDir(string? libraryRoot) =>
        string.IsNullOrWhiteSpace(libraryRoot) ? null : Path.Combine(libraryRoot, ".podcasts");

    /// <summary>Total bytes occupied by downloaded episodes under the download root.</summary>
    public static long DownloadBytes(string? libraryRoot)
    {
        var dir = DownloadDir(libraryRoot);
        if (dir is null || !Directory.Exists(dir))
        {
            return 0;
        }
        try
        {
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { /* racing delete */ }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Deletes every downloaded episode under the download root. Returns bytes freed.</summary>
    /// <summary>
    /// Deletes one feed's download directory ({root}/.podcasts/{feedId}/) - the unsubscribe
    /// sweep. Best-effort like ClearDownloads; an in-use file survives until the next pass.
    /// </summary>
    public static void ClearDownloadsForFeed(string? libraryRoot, long feedId)
    {
        var dir = DownloadDir(libraryRoot);
        if (dir is null)
        {
            return;
        }

        var feedDir = Path.Combine(dir, feedId.ToString());
        if (!Directory.Exists(feedDir))
        {
            return;
        }

        try
        {
            Directory.Delete(feedDir, recursive: true);
        }
        catch
        {
            // Best-effort; a currently-playing episode holds its file open.
        }
    }

    public static long ClearDownloads(string? libraryRoot)
    {
        var dir = DownloadDir(libraryRoot);
        if (dir is null || !Directory.Exists(dir))
        {
            return 0;
        }
        var freed = DownloadBytes(libraryRoot);
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                try { Directory.Delete(sub, recursive: true); } catch { }
            }
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch
        {
            // Best-effort; partial clears are fine - the next pass picks up the rest.
        }
        return freed;
    }

    public static string FormatBytes(long bytes)
    {
        // Podcast surfaces stay one-decimal ("3.2 GB"); the reduction is shared.
        var (size, unit, unitIndex) = Helpers.FormatHelper.ReduceBytes(bytes);
        return unitIndex == 0 ? $"{bytes} B" : $"{size:0.#} {unit}";
    }
}
