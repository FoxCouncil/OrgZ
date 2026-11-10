// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Serilog;

namespace OrgZ.Helpers;

/// <summary>
/// Keeps paths that came FROM a device on that device.
///
/// A player's database stores where each track lives as text, and OrgZ turns that text into a
/// path on this computer by joining it to the device's mount folder. The text is whatever the
/// database says. A database that was edited, damaged, or made on purpose can say
/// <c>..\..\Users\you\Documents\thesis.docx</c>, and "Remove from iPod" would then delete that
/// file from the computer. Every path built from device text is checked here before it is
/// trusted, and nothing outside the mount folder is ever deleted on a device's say-so.
/// </summary>
internal static class DevicePath
{
    private static readonly ILogger _log = Logging.For("DevicePath");

    /// <summary>
    /// True when <paramref name="path"/> is strictly inside <paramref name="root"/>: not the
    /// root itself, and not somewhere else reached through <c>..</c> or a rooted path.
    /// </summary>
    internal static bool IsUnder(string? root, string? path)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var fullRoot = Path.GetFullPath(root);
            var full = Path.GetFullPath(path);

            // "E:\" already ends in a separator; "E:\iPod" does not, and without one "E:\iPod2"
            // would pass as being inside it.
            var prefix = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

            return full.Length > prefix.Length && full.StartsWith(prefix, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Joins a location the device supplied to its mount folder. Returns null when the result
    /// would not be inside that folder. A path that passes is returned exactly as
    /// <see cref="Path.Combine(string, string)"/> built it, because callers use it as a key.
    /// </summary>
    internal static string? ResolveUnder(string root, string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
        {
            return null;
        }

        string combined;
        try
        {
            combined = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        }
        catch (ArgumentException)
        {
            return null;
        }

        return IsUnder(root, combined) ? combined : null;
    }

    /// <summary>
    /// Deletes a device's file. A path outside <paramref name="root"/> is left alone and
    /// logged. Returns true when a file was deleted.
    /// </summary>
    internal static bool DeleteIfUnder(string root, string? path)
    {
        if (!WarnIfOutside(root, path))
        {
            return false;
        }

        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    /// <summary>True when the path is inside the root. Logs the refusal otherwise.</summary>
    internal static bool WarnIfOutside(string root, string? path)
    {
        if (IsUnder(root, path))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            _log.Warning("Leaving {Path} alone: the device database points outside the device at {Root}", path, root);
        }

        return false;
    }
}
