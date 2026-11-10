// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using OrgZ.Services.DeviceHelper;

namespace OrgZ.Tests;

/// <summary>
/// The file the LocalSystem service opens for a client. A path is only a name: the folder it
/// points into can be replaced by a junction after the ownership check has passed. These tests
/// pin that the check is made again on the open handle, at the file's REAL location, and that
/// nothing is emptied or left behind when it fails.
/// </summary>
public class PrivilegedFileTests : IDisposable
{
    private const string Owner = "S-1-5-21-1111111111-2222222222-3333333333-1001";
    private const string Stranger = "S-1-5-18";

    private readonly string _root = Directory.CreateTempSubdirectory("orgz-privfile-").FullName;

    // Junctions made by a test. Each is removed on its own first: a recursive delete must
    // never be the thing that decides what happens at a link.
    private readonly List<string> _junctions = [];

    public void Dispose()
    {
        foreach (var junction in _junctions)
        {
            try
            {
                Directory.Delete(junction, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ── The rule ──────────────────────────────────────────────

    [Fact]
    public void A_new_file_is_judged_by_the_folder_it_really_landed_in()
    {
        string? asked = null;
        var folder = Path.Combine(_root, "AppData");

        var refusal = PrivilegedFile.RefusalFor(Path.Combine(folder, "p.jsonl"), created: true, Owner,
            dir => { asked = dir; return Owner; }, () => throw new InvalidOperationException("a new file's own owner is the daemon"));

        Assert.Null(refusal);
        Assert.Equal(folder, asked);
    }

    [Fact]
    public void A_new_file_that_landed_in_somebody_elses_folder_is_refused()
    {
        var refusal = PrivilegedFile.RefusalFor(Path.Combine(_root, "System32", "p.jsonl"), created: true, Owner, _ => Stranger, () => Owner);

        Assert.NotNull(refusal);
        Assert.Contains(Stranger, refusal);
    }

    [Fact]
    public void A_file_that_already_existed_is_judged_by_its_own_owner()
    {
        Assert.Null(PrivilegedFile.RefusalFor(@"C:\x\p.jsonl", created: false, Owner, _ => Stranger, () => Owner));
        Assert.NotNull(PrivilegedFile.RefusalFor(@"C:\x\p.jsonl", created: false, Owner, _ => Owner, () => Stranger));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_file_whose_real_location_cannot_be_read_is_refused(string? real)
    {
        Assert.NotNull(PrivilegedFile.RefusalFor(real, created: true, Owner, _ => Owner, () => Owner));
    }

    [Fact]
    public void An_owner_that_cannot_be_read_is_refused()
    {
        Assert.NotNull(PrivilegedFile.RefusalFor(@"C:\x\p.jsonl", created: true, Owner, _ => null, () => Owner));
        Assert.NotNull(PrivilegedFile.RefusalFor(@"C:\x\p.jsonl", created: false, Owner, _ => Owner, () => null));
    }

    [Theory]
    [InlineData(@"\\?\C:\Users\me\p.jsonl", @"C:\Users\me\p.jsonl")]
    [InlineData(@"\\?\UNC\nas\music\p.jsonl", @"\\nas\music\p.jsonl")]
    [InlineData(@"C:\plain\p.jsonl", @"C:\plain\p.jsonl")]
    public void The_device_prefix_windows_returns_is_removed(string final, string expected)
    {
        Assert.Equal(expected, PrivilegedFile.StripDevicePrefix(final));
    }

    // ── Opening, against the real filesystem ──────────────────

    [Fact]
    public void A_file_in_the_owners_folder_is_created_and_can_be_written()
    {
        var path = Path.Combine(_root, "progress.jsonl");

        using (var stream = PrivilegedFile.CreateForWrite(path, Owner, _ => path, _ => Owner, _ => Owner))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write("hello");
        }

        Assert.Equal("hello", File.ReadAllText(path));
    }

    [Fact]
    public void An_existing_file_of_the_owners_is_emptied()
    {
        var path = Path.Combine(_root, "progress.jsonl");
        File.WriteAllText(path, "from the last job");

        using (PrivilegedFile.CreateForWrite(path, Owner, _ => path, _ => Owner, _ => Owner))
        {
        }

        Assert.Equal(0, new FileInfo(path).Length);
    }

    [Fact]
    public void An_existing_file_that_fails_the_check_keeps_its_contents()
    {
        var path = Path.Combine(_root, "somebody-elses.txt");
        File.WriteAllText(path, "keep me");

        Assert.Throws<UnauthorizedAccessException>(() => PrivilegedFile.CreateForWrite(path, Owner, _ => path, _ => Owner, _ => Stranger));

        Assert.Equal("keep me", File.ReadAllText(path));
    }

    [Fact]
    public void A_new_file_that_fails_the_check_is_not_left_behind()
    {
        var path = Path.Combine(_root, "new.jsonl");

        Assert.Throws<UnauthorizedAccessException>(() => PrivilegedFile.CreateForWrite(path, Owner, _ => path, _ => Stranger, _ => Owner));

        Assert.False(File.Exists(path));
    }

    // ── The attack itself: a folder that is really a junction ─

    private (string Mine, string Theirs, string Link) MakeJunction()
    {
        var mine = Directory.CreateDirectory(Path.Combine(_root, "mine")).FullName;
        var theirs = Directory.CreateDirectory(Path.Combine(_root, "theirs")).FullName;
        var link = Path.Combine(mine, "link");

        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, theirs },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        mklink.WaitForExit(10_000);
        Assert.True(Directory.Exists(link), "could not create the junction this test needs");
        _junctions.Add(link);

        return (mine, theirs, link);
    }

    private static string? OwnerByFolderName(string directory)
        => directory.TrimEnd('\\').EndsWith("theirs", StringComparison.OrdinalIgnoreCase) ? Stranger : Owner;

    [Fact]
    public void Windows_reports_the_real_location_of_a_file_opened_through_a_junction()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var (_, theirs, link) = MakeJunction();
        File.WriteAllText(Path.Combine(theirs, "p.jsonl"), "x");

        using var stream = new FileStream(Path.Combine(link, "p.jsonl"), FileMode.Open, FileAccess.Read);
        var real = PrivilegedFile.FinalPathOf(stream.SafeFileHandle);

        Assert.NotNull(real);
        Assert.EndsWith(@"\theirs\p.jsonl", real, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\link\", real, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_file_reached_through_a_junction_into_somebody_elses_folder_is_not_emptied()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var (_, theirs, link) = MakeJunction();
        var victim = Path.Combine(theirs, "p.jsonl");
        File.WriteAllText(victim, "keep me");

        // The path names the owner's folder. Only the handle knows where the file really is.
        Func<Microsoft.Win32.SafeHandles.SafeFileHandle, string?> finalPathOf = PrivilegedFile.FinalPathOf;
        Assert.Throws<UnauthorizedAccessException>(() =>
            PrivilegedFile.CreateForWrite(Path.Combine(link, "p.jsonl"), Owner, finalPathOf, OwnerByFolderName, _ => Stranger));

        Assert.Equal("keep me", File.ReadAllText(victim));
    }

    [Fact]
    public void A_file_created_through_a_junction_into_somebody_elses_folder_is_removed_again()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var (_, theirs, link) = MakeJunction();

        Func<Microsoft.Win32.SafeHandles.SafeFileHandle, string?> finalPathOf = PrivilegedFile.FinalPathOf;
        Assert.Throws<UnauthorizedAccessException>(() =>
            PrivilegedFile.CreateForWrite(Path.Combine(link, "new.jsonl"), Owner, finalPathOf, OwnerByFolderName, _ => Owner));

        Assert.Empty(Directory.GetFiles(theirs));
    }

    [Fact]
    public void A_file_in_the_owners_real_folder_passes_with_the_real_lookups()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var (mine, _, _) = MakeJunction();
        var path = Path.Combine(mine, "p.jsonl");

        using (PrivilegedFile.CreateForWrite(path, Owner, PrivilegedFile.FinalPathOf, OwnerByFolderName, _ => Owner))
        {
        }

        Assert.True(File.Exists(path));
    }
}
