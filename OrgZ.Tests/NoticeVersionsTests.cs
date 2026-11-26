// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OrgZ.Tests;

/// <summary>
/// NOTICE.md tells a user which third-party packages are in OrgZ and at which version; for
/// the LGPL ones (libVLC, TagLib) that statement is a licence duty. The versions are read
/// here from the project file that builds the app and compared with the document, so a
/// package upgrade that forgets the document fails a test.
/// </summary>
public class NoticeVersionsTests
{
    private static string RepoRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "OrgZ.csproj")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("OrgZ.csproj was not found above " + AppContext.BaseDirectory);
    }

    /// <summary>Each package the app's project file references, with its version.</summary>
    private static Dictionary<string, string> PackagesOfTheApp()
        => XDocument.Load(Path.Combine(RepoRoot(), "OrgZ.csproj"))
            .Descendants("PackageReference")
            .ToDictionary(p => (string)p.Attribute("Include")!, p => (string)p.Attribute("Version")!, StringComparer.Ordinal);

    /// <summary>Each table row of NOTICE.md that names a package and a version.</summary>
    private static Dictionary<string, string> VersionsInTheNotice()
    {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(Path.Combine(RepoRoot(), "NOTICE.md")))
        {
            var row = Regex.Match(line, @"^\|\s*(?<name>[A-Za-z][A-Za-z0-9_.]+)\s*\|\s*(?<version>\d[0-9A-Za-z.+-]*)\s*\|");
            if (row.Success)
            {
                rows[row.Groups["name"].Value] = row.Groups["version"].Value;
            }
        }

        return rows;
    }

    [Fact]
    public void Every_package_of_the_app_is_in_the_notice_at_the_version_the_app_is_built_with()
    {
        var notice = VersionsInTheNotice();

        var wrong = PackagesOfTheApp()
            .Select(p => notice.TryGetValue(p.Key, out var stated)
                ? stated == p.Value ? null : $"{p.Key}: the app is built with {p.Value}, NOTICE.md says {stated}"
                : $"{p.Key} {p.Value} is not in NOTICE.md")
            .Where(problem => problem is not null)
            .ToList();

        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    [Fact]
    public void The_notice_names_no_package_that_the_app_does_not_use()
    {
        var app = PackagesOfTheApp();

        var gone = VersionsInTheNotice().Keys.Where(name => !app.ContainsKey(name)).ToList();

        Assert.True(gone.Count == 0, "NOTICE.md lists packages that OrgZ.csproj does not reference: " + string.Join(", ", gone));
    }
}
