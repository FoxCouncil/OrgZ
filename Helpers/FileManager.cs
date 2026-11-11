// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Helpers;

/// <summary>
/// What each system calls the program that shows files. The command that reveals a track on
/// disk opens Explorer on Windows, Finder on macOS and the desktop's file manager on Linux,
/// and its menu label says which.
/// </summary>
internal static class FileManager
{
    /// <summary>The menu label for "reveal this file" on the system OrgZ is running on.</summary>
    internal static string ShowLabel { get; } =
        OperatingSystem.IsWindows() ? "Show in Explorer"
        : OperatingSystem.IsMacOS() ? "Show in Finder"
        : "Show in File Manager";
}
