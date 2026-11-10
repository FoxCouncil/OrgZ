// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Helpers;

/// <summary>
/// Decides whether two paths that differ only in letter case are one file or two.
///
/// On Windows and a default macOS volume, <c>Foo.mp3</c> and <c>foo.mp3</c> are the same file.
/// On Linux, and on a case-sensitive macOS or NAS volume, they are two files that can sit side
/// by side. Which one applies is a property of the volume, not of the operating system, so the
/// answer is read from the folder itself: if it lists both spellings, there are two files.
/// </summary>
internal static class CaseTwins
{
    internal enum Verdict
    {
        /// <summary>The folder holds a single entry that both spellings reach.</summary>
        OneFile,

        /// <summary>The folder lists both spellings as separate entries.</summary>
        TwoFiles,

        /// <summary>The folder could not be read, or holds neither spelling.</summary>
        Unknown,
    }

    /// <summary>
    /// True when the two paths name one file. When the disk cannot say (the drive is offline),
    /// the operating system's usual behaviour decides: one file everywhere except Linux.
    /// </summary>
    internal static bool AreOneFile(string a, string b)
        => Compare(a, b, ListNames) switch
        {
            Verdict.OneFile => true,
            Verdict.TwoFiles => false,
            _ => !OperatingSystem.IsLinux(),
        };

    /// <summary>
    /// The verdict, with the folder listing passed in. <paramref name="listNames"/> returns the
    /// entry names of a folder, or null when the folder does not exist or cannot be read.
    /// </summary>
    internal static Verdict Compare(string a, string b, Func<string, IEnumerable<string>?> listNames)
    {
        string[] partsA;
        string[] partsB;
        string parent;

        try
        {
            var fullA = Path.GetFullPath(a);
            var fullB = Path.GetFullPath(b);
            var root = Path.GetPathRoot(fullA) ?? string.Empty;

            if (!string.Equals(root, Path.GetPathRoot(fullB), StringComparison.OrdinalIgnoreCase))
            {
                return Verdict.Unknown;
            }

            partsA = Split(fullA[root.Length..]);
            partsB = Split(fullB[root.Length..]);
            parent = root;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Verdict.Unknown;
        }

        if (partsA.Length != partsB.Length)
        {
            return Verdict.Unknown;
        }

        for (var i = 0; i < partsA.Length; i++)
        {
            if (string.Equals(partsA[i], partsB[i], StringComparison.Ordinal))
            {
                parent = Path.Combine(parent, partsA[i]);
                continue;
            }

            if (!string.Equals(partsA[i], partsB[i], StringComparison.OrdinalIgnoreCase))
            {
                return Verdict.Unknown;   // not case twins at all
            }

            var names = listNames(parent);
            if (names is null)
            {
                return Verdict.Unknown;
            }

            var spellings = names
                .Where(n => string.Equals(n, partsA[i], StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (spellings.Count == 0)
            {
                return Verdict.Unknown;
            }

            if (spellings.Count > 1)
            {
                return Verdict.TwoFiles;
            }

            // One entry: follow it down, under the spelling the disk actually uses.
            parent = Path.Combine(parent, spellings[0]);
        }

        return Verdict.OneFile;
    }

    private static string[] Split(string relative)
        => relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

    private static IEnumerable<string>? ListNames(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return null;
            }

            return Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).OfType<string>().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
