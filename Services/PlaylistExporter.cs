// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Text;
using System.Xml.Linq;

namespace OrgZ.Services;

public static class PlaylistExporter
{
    /// <summary>
    /// <paramref name="relativeTo"/> writes track paths relative to that folder. Tracks outside
    /// it stay absolute.
    /// </summary>
    /// <summary>The comment directive carrying a playlist's virtual sidebar folder. Valid M3U -
    /// every other player skips unknown # lines - so folder membership travels inside the file
    /// with no sidecar index to drift.</summary>
    public const string FolderDirective = "#ORGZ-FOLDER:";

    /// <summary>The comment directive carrying a playlist's year - the album's year for a one-album
    /// playlist. Stated rather than worked out from the tracks, because a mix or a compilation has
    /// no single year to find. Valid M3U for the same reason as <see cref="FolderDirective"/>.</summary>
    public const string YearDirective = "#ORGZ-YEAR:";

    /// <summary>
    /// A year from a directive's value: four digits, or the first four of a full date such as
    /// "1988-07-04". Null for anything else, so a malformed line reads as no year at all.
    /// </summary>
    public static int? ParseYear(string? value)
    {
        var v = value?.Trim() ?? string.Empty;
        if (v.Length < 4 || !v[..4].All(char.IsAsciiDigit) || (v.Length > 4 && char.IsAsciiDigit(v[4])))
        {
            return null;
        }
        var year = int.Parse(v[..4], System.Globalization.CultureInfo.InvariantCulture);
        return year > 0 ? year : null;
    }

    public static void ExportM3U8(string outputPath, string playlistName, IReadOnlyList<MediaItem> tracks, string? relativeTo = null, string? folder = null, int? year = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine($"#PLAYLIST:{playlistName}");

        if (!string.IsNullOrEmpty(folder))
        {
            sb.AppendLine($"{FolderDirective}{folder}");
        }

        if (year is { } y)
        {
            sb.AppendLine($"{YearDirective}{y:D4}");
        }

        foreach (var track in tracks)
        {
            if (string.IsNullOrEmpty(track.FilePath))
            {
                continue;
            }

            var duration = (int)(track.Duration?.TotalSeconds ?? -1);
            var display = !string.IsNullOrWhiteSpace(track.Artist)
                ? $"{track.Artist} - {track.Title ?? "Unknown"}"
                : track.Title ?? track.FileName ?? "Unknown";

            sb.AppendLine($"#EXTINF:{duration},{display}");
            sb.AppendLine(RelativeOrAbsolute(track.FilePath, relativeTo));
        }

        File.WriteAllText(outputPath, sb.ToString(), Encoding.UTF8);
    }

    /// <summary>
    /// Path relative to <paramref name="root"/>, or the original when it falls outside -
    /// GetRelativePath would otherwise return an unportable ".." chain.
    /// </summary>
    private static string RelativeOrAbsolute(string filePath, string? root)
    {
        if (string.IsNullOrEmpty(root))
        {
            return filePath;
        }

        try
        {
            var relative = Path.GetRelativePath(root, filePath);
            return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
                ? filePath
                : relative;
        }
        catch (Exception)
        {
            // Different volumes, or a malformed path - absolute is still correct, just longer.
            return filePath;
        }
    }

    public static void ExportPLS(string outputPath, string playlistName, IReadOnlyList<MediaItem> tracks)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[playlist]");

        int idx = 0;
        foreach (var track in tracks)
        {
            if (string.IsNullOrEmpty(track.FilePath))
            {
                continue;
            }

            idx++;
            var display = !string.IsNullOrWhiteSpace(track.Artist)
                ? $"{track.Artist} - {track.Title ?? "Unknown"}"
                : track.Title ?? track.FileName ?? "Unknown";

            sb.AppendLine($"File{idx}={track.FilePath}");
            sb.AppendLine($"Title{idx}={display}");
            sb.AppendLine($"Length{idx}={(int)(track.Duration?.TotalSeconds ?? -1)}");
        }

        sb.AppendLine($"NumberOfEntries={idx}");
        sb.AppendLine("Version=2");

        File.WriteAllText(outputPath, sb.ToString(), Encoding.UTF8);
    }

    public static void ExportXSPF(string outputPath, string playlistName, IReadOnlyList<MediaItem> tracks)
    {
        XNamespace ns = "http://xspf.org/ns/0/";

        var trackList = new XElement(ns + "trackList");

        foreach (var track in tracks)
        {
            if (string.IsNullOrEmpty(track.FilePath))
            {
                continue;
            }

            var trackEl = new XElement(ns + "track",
                new XElement(ns + "location", new Uri(track.FilePath).AbsoluteUri));

            if (!string.IsNullOrWhiteSpace(track.Title))
            {
                trackEl.Add(new XElement(ns + "title", track.Title));
            }

            if (!string.IsNullOrWhiteSpace(track.Artist))
            {
                trackEl.Add(new XElement(ns + "creator", track.Artist));
            }

            if (!string.IsNullOrWhiteSpace(track.Album))
            {
                trackEl.Add(new XElement(ns + "album", track.Album));
            }

            if (track.Duration.HasValue)
            {
                trackEl.Add(new XElement(ns + "duration", (long)track.Duration.Value.TotalMilliseconds));
            }

            trackList.Add(trackEl);
        }

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "playlist",
                new XAttribute("version", "1"),
                new XElement(ns + "title", playlistName),
                trackList));

        doc.Save(outputPath);
    }
}
