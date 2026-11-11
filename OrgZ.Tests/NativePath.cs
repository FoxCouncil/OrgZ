// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics.CodeAnalysis;

namespace OrgZ.Tests;

/// <summary>
/// Lets a test write a path once, the Windows way, and run on every platform. The code under
/// test builds paths with the running platform's separator, so a literal C:\Music\x only
/// matches on Windows.
/// </summary>
internal static class NativePath
{
    /// <summary>C:\Music\x on Windows, /Music/x everywhere else.</summary>
    [return: NotNullIfNotNull(nameof(windowsPath))]
    public static string? Of(string? windowsPath)
    {
        if (windowsPath is null || OperatingSystem.IsWindows())
        {
            return windowsPath;
        }

        var path = windowsPath.Replace('\\', '/');
        return path.Length >= 2 && path[1] == ':' ? path[2..] : path;
    }
}
