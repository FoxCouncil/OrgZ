// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Xml.Linq;

namespace OrgZ.Services;

public class PlaylistImportResult
{
    public string Name { get; init; } = string.Empty;

    /// <summary>Virtual sidebar folder from an <c>#ORGZ-FOLDER:</c> directive; empty = root.</summary>
    public string Folder { get; init; } = string.Empty;

    /// <summary>Year from an <c>#ORGZ-YEAR:</c> directive; null when the file states none.</summary>
    public int? Year { get; init; }

    public List<string> TrackPaths { get; init; } = [];
}

public static class PlaylistImporter
{
    public static PlaylistImportResult Import(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".m3u" or ".m3u8" => ParseM3U(filePath),
            ".pls" => ParsePLS(filePath),
            ".xspf" => ParseXSPF(filePath),
            _ => new PlaylistImportResult { Name = Path.GetFileNameWithoutExtension(filePath) }
        };
    }

    private static PlaylistImportResult ParseM3U(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath) ?? ".";
        var name = Path.GetFileNameWithoutExtension(filePath);
        var folder = string.Empty;
        int? year = null;
        var paths = new List<string>();

        foreach (var line in File.ReadLines(filePath))
        {
            var trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (trimmed.StartsWith("#PLAYLIST:", StringComparison.OrdinalIgnoreCase))
            {
                name = trimmed[10..].Trim();
                continue;
            }

            if (trimmed.StartsWith(PlaylistExporter.FolderDirective, StringComparison.OrdinalIgnoreCase))
            {
                folder = PlaylistFolderSync.NormalizeFolder(trimmed[PlaylistExporter.FolderDirective.Length..]);
                continue;
            }

            if (trimmed.StartsWith(PlaylistExporter.YearDirective, StringComparison.OrdinalIgnoreCase))
            {
                year = PlaylistExporter.ParseYear(trimmed[PlaylistExporter.YearDirective.Length..]);
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                continue;
            }

            // Resolve relative paths against the playlist file's directory
            var resolved = IsAbsolutePath(trimmed)
                ? trimmed
                : Path.GetFullPath(trimmed, dir);

            paths.Add(resolved);
        }

        return new PlaylistImportResult { Name = name, Folder = folder, Year = year, TrackPaths = paths };
    }

    // Playlists are portable - treat Windows drive-letter and UNC paths as absolute on any
    // host so round-trips across OSes preserve paths verbatim. Path.IsPathRooted only
    // recognises the native rooting convention.
    private static bool IsAbsolutePath(string p)
    {
        if (Path.IsPathRooted(p))
        {
            return true;
        }

        if (p.Length >= 3 && char.IsLetter(p[0]) && p[1] == ':' && (p[2] == '\\' || p[2] == '/'))
        {
            return true;
        }

        if (p.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static PlaylistImportResult ParsePLS(string filePath)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        var dir = Path.GetDirectoryName(filePath) ?? ".";
        var entries = new SortedDictionary<int, string>();

        foreach (var line in File.ReadLines(filePath))
        {
            var trimmed = line.Trim();

            if (!trimmed.StartsWith("File", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var eqIdx = trimmed.IndexOf('=');
            if (eqIdx < 0)
            {
                continue;
            }

            var numStr = trimmed[4..eqIdx];
            if (!int.TryParse(numStr, out var num))
            {
                continue;
            }

            var path = trimmed[(eqIdx + 1)..].Trim();
            var resolved = IsAbsolutePath(path)
                ? path
                : Path.GetFullPath(path, dir);

            entries[num] = resolved;
        }

        return new PlaylistImportResult { Name = name, TrackPaths = [.. entries.Values] };
    }

    private static PlaylistImportResult ParseXSPF(string filePath)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        var paths = new List<string>();

        try
        {
            XNamespace ns = "http://xspf.org/ns/0/";
            var doc = XDocument.Load(filePath);
            var root = doc.Root;

            var titleEl = root?.Element(ns + "title");
            if (!string.IsNullOrWhiteSpace(titleEl?.Value))
            {
                name = titleEl.Value;
            }

            var trackList = root?.Element(ns + "trackList");
            if (trackList != null)
            {
                foreach (var track in trackList.Elements(ns + "track"))
                {
                    var location = track.Element(ns + "location")?.Value;
                    if (string.IsNullOrWhiteSpace(location))
                    {
                        continue;
                    }

                    try
                    {
                        var uri = new Uri(location);
                        if (uri.IsFile)
                        {
                            paths.Add(uri.LocalPath);
                        }
                    }
                    catch
                    {
                        // If it's not a valid URI, treat it as a raw path
                        paths.Add(location);
                    }
                }
            }
        }
        catch
        {
            // Malformed XML
        }

        return new PlaylistImportResult { Name = name, TrackPaths = paths };
    }
}
