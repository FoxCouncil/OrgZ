// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Globalization;
using OrgZ.Services.DeviceHelper;

namespace OrgZ.Tests;

/// <summary>
/// The root daemon on macOS and Linux works for one ordinary account. These tests pin that a
/// path that account names is held to what the account could do alone: a file it does not own
/// is not read, and the daemon never makes or empties a file somewhere the account could not.
/// The cases that ask the real system who owns a file run on macOS and Linux only.
/// </summary>
public class UnixFileOwnerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("orgz-unixowner-").FullName;

    // Links made by a test. Each is removed on its own first: a recursive delete must never
    // be the thing that decides what happens at a link.
    private readonly List<string> _links = [];

    public void Dispose()
    {
        foreach (var link in _links)
        {
            try
            {
                File.Delete(link);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string NewFile(string name, string content = "keep me")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return path;
    }

    private string NewLink(string name, string target)
    {
        var link = Path.Combine(_root, name);
        File.CreateSymbolicLink(link, target);
        _links.Add(link);
        return link;
    }

    private static UnixFileOwner.Info Ordinary(uint uid) => new(uid, IsRegularFile: true);

    // ── Which process is the daemon ───────────────────────────

    [Fact]
    public void Root_started_in_daemon_mode_is_the_daemon()
    {
        Assert.True(PrivilegedPaths.IsUnixDaemon(0, ["/opt/OrgZ/OrgZ", "--device-helper"]));
    }

    [Fact]
    public void A_person_who_starts_the_app_as_root_is_not_the_daemon()
    {
        Assert.False(PrivilegedPaths.IsUnixDaemon(0, ["/opt/OrgZ/OrgZ"]));
    }

    [Fact]
    public void Daemon_mode_under_an_ordinary_account_is_not_the_daemon()
    {
        Assert.False(PrivilegedPaths.IsUnixDaemon(501, ["/opt/OrgZ/OrgZ", "--device-helper"]));
    }

    // ── The progress file the daemon writes ───────────────────

    [Fact]
    public void The_daemon_does_not_make_a_file_that_is_not_there()
    {
        var path = Path.Combine(_root, "absent.jsonl");

        var ex = Assert.Throws<UnauthorizedAccessException>(() => PrivilegedFile.OpenExistingForWrite(path, 501, _ => Ordinary(501)));

        Assert.Contains("must exist", ex.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void A_file_the_owner_owns_is_emptied_and_written()
    {
        var path = NewFile("progress.jsonl", "old run");

        using (var stream = PrivilegedFile.OpenExistingForWrite(path, 501, _ => Ordinary(501)))
        {
            stream.Write("new"u8);
        }

        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public void A_file_somebody_else_owns_is_refused_and_keeps_its_content()
    {
        var path = NewFile("theirs.txt");

        var ex = Assert.Throws<UnauthorizedAccessException>(() => PrivilegedFile.OpenExistingForWrite(path, 501, _ => Ordinary(0)));

        Assert.Contains("owned by 0", ex.Message);
        Assert.Equal("keep me", File.ReadAllText(path));
    }

    [Fact]
    public void A_file_whose_owner_cannot_be_read_is_refused_and_keeps_its_content()
    {
        var path = NewFile("unknown.txt");

        Assert.Throws<UnauthorizedAccessException>(() => PrivilegedFile.OpenExistingForWrite(path, 501, _ => null));

        Assert.Equal("keep me", File.ReadAllText(path));
    }

    [Fact]
    public void Something_that_is_not_an_ordinary_file_is_refused()
    {
        var path = NewFile("pipe-like.txt");

        var ex = Assert.Throws<UnauthorizedAccessException>(() => PrivilegedFile.OpenExistingForWrite(path, 501, _ => new UnixFileOwner.Info(501, IsRegularFile: false)));

        Assert.Contains("not an ordinary file", ex.Message);
        Assert.Equal("keep me", File.ReadAllText(path));
    }

    [Fact]
    public void A_refused_file_is_not_left_open()
    {
        var path = NewFile("released.txt");

        Assert.Throws<UnauthorizedAccessException>(() => PrivilegedFile.OpenExistingForWrite(path, 501, _ => Ordinary(0)));

        // A handle left open would hold the write share and this open would fail.
        using var again = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    // ── The client makes the file first ───────────────────────

    [SkippableFact]
    public void The_client_makes_an_empty_progress_file_for_the_daemon()
    {
        Skip.If(OperatingSystem.IsWindows(), "The Windows service creates the file itself");
        var path = Path.Combine(_root, "made-by-client.jsonl");

        PrivilegedFile.EnsureExists(path);

        Assert.True(File.Exists(path));
        Assert.Equal(0, new FileInfo(path).Length);
    }

    [SkippableFact]
    public void Making_the_progress_file_does_not_empty_one_that_is_there()
    {
        Skip.If(OperatingSystem.IsWindows(), "The Windows service creates the file itself");
        var path = NewFile("already.jsonl");

        PrivilegedFile.EnsureExists(path);

        Assert.Equal("keep me", File.ReadAllText(path));
    }

    [SkippableFact]
    public void On_Windows_the_client_leaves_the_progress_file_to_the_service()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only rule");
        var path = Path.Combine(_root, "left-alone.jsonl");

        PrivilegedFile.EnsureExists(path);

        Assert.False(File.Exists(path));
    }

    // ── What the real system answers (macOS and Linux) ────────

    [SkippableFact]
    public void A_file_this_account_made_is_owned_by_this_account()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");
        var path = NewFile("mine.txt");

        var info = UnixFileOwner.Of(path);

        Assert.NotNull(info);
        Assert.Equal(UnixFileOwner.EffectiveUid(), info.Value.Uid);
        Assert.True(info.Value.IsRegularFile);
    }

    [SkippableFact]
    public void A_folder_is_not_an_ordinary_file()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");

        var info = UnixFileOwner.Of(_root);

        Assert.NotNull(info);
        Assert.Equal(UnixFileOwner.EffectiveUid(), info.Value.Uid);
        Assert.False(info.Value.IsRegularFile);
    }

    [SkippableFact]
    public void The_system_password_file_is_owned_by_root()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");

        var info = UnixFileOwner.Of("/etc/passwd");

        Assert.NotNull(info);
        Assert.Equal(0u, info.Value.Uid);
        Assert.True(info.Value.IsRegularFile);
    }

    [SkippableFact]
    public void A_link_reports_the_owner_of_the_file_it_leads_to()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");
        Skip.If(UnixFileOwner.EffectiveUid() == 0, "Needs an ordinary account");
        var link = NewLink("looks-mine", "/etc/passwd");

        var info = UnixFileOwner.Of(link);

        Assert.NotNull(info);
        Assert.Equal(0u, info.Value.Uid);
    }

    [SkippableFact]
    public void A_path_that_leads_nowhere_has_no_owner()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");

        Assert.Null(UnixFileOwner.Of(Path.Combine(_root, "absent")));
    }

    [SkippableFact]
    public void An_open_file_reports_its_owner()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");
        var path = NewFile("open.txt");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read);

        var info = UnixFileOwner.Of(stream.SafeFileHandle);

        Assert.NotNull(info);
        Assert.Equal(UnixFileOwner.EffectiveUid(), info.Value.Uid);
        Assert.True(info.Value.IsRegularFile);
    }

    [SkippableFact]
    public void A_file_opened_through_a_link_reports_the_owner_of_the_real_file()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");
        Skip.If(UnixFileOwner.EffectiveUid() == 0, "Needs an ordinary account");
        var link = NewLink("open-link", "/etc/passwd");
        using var stream = new FileStream(link, FileMode.Open, FileAccess.Read);

        var info = UnixFileOwner.Of(stream.SafeFileHandle);

        Assert.NotNull(info);
        Assert.Equal(0u, info.Value.Uid);
    }

    // ── The rule with the real answer ─────────────────────────

    [SkippableFact]
    public void The_rule_allows_a_file_this_account_owns()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");
        var me = UnixFileOwner.EffectiveUid();
        var path = NewFile("song.mp3");

        Assert.True(PrivilegedPaths.Decide(path, mayCreate: false, Text(me), target => UnixFileOwner.OwnerTextOf(target, me), out var reason));
        Assert.Equal(string.Empty, reason);
    }

    [SkippableFact]
    public void The_rule_refuses_a_root_file_named_directly()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");
        Skip.If(UnixFileOwner.EffectiveUid() == 0, "Needs an ordinary account");
        var me = UnixFileOwner.EffectiveUid();

        Assert.False(PrivilegedPaths.Decide("/etc/passwd", mayCreate: false, Text(me), target => UnixFileOwner.OwnerTextOf(target, me), out var reason));
        Assert.Contains("owned by 0", reason);
    }

    [SkippableFact]
    public void The_rule_refuses_a_root_file_reached_through_a_link_in_this_accounts_folder()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");
        Skip.If(UnixFileOwner.EffectiveUid() == 0, "Needs an ordinary account");
        var me = UnixFileOwner.EffectiveUid();
        var link = NewLink("song-link.mp3", "/etc/passwd");

        Assert.False(PrivilegedPaths.Decide(link, mayCreate: false, Text(me), target => UnixFileOwner.OwnerTextOf(target, me), out var reason));
        Assert.Contains("owned by 0", reason);
    }

    [SkippableFact]
    public void The_rule_refuses_a_new_folder_under_a_root_folder()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");
        Skip.If(UnixFileOwner.EffectiveUid() == 0, "Needs an ordinary account");
        var me = UnixFileOwner.EffectiveUid();

        Assert.False(PrivilegedPaths.Decide("/etc/orgz-not-there/album", mayCreate: true, Text(me), target => UnixFileOwner.OwnerTextOf(target, me), out var reason));
        Assert.Contains("owned by 0", reason);
    }

    [SkippableFact]
    public void The_daemon_open_refuses_a_root_file_reached_through_a_link()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");
        Skip.If(UnixFileOwner.EffectiveUid() == 0, "Needs an ordinary account");

        // The account cannot open /etc/passwd for writing, so the stand-in is a file it does
        // own, checked against a different owner. The lookup is the real one.
        var real = NewFile("real.txt");
        var link = NewLink("progress-link.jsonl", real);
        var somebodyElse = UnixFileOwner.EffectiveUid() + 1;

        Assert.Throws<UnauthorizedAccessException>(() => PrivilegedFile.OpenExistingForWrite(link, somebodyElse, UnixFileOwner.Of));

        Assert.Equal("keep me", File.ReadAllText(real));
    }

    [SkippableFact]
    public void The_daemon_open_empties_a_file_this_account_owns()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");
        var path = NewFile("progress-real.jsonl", "old run");

        using (var stream = PrivilegedFile.OpenExistingForWrite(path, UnixFileOwner.EffectiveUid(), UnixFileOwner.Of))
        {
            stream.Write("new"u8);
        }

        Assert.Equal("new", File.ReadAllText(path));
    }

    // ── Volumes that ignore ownership (macOS) ─────────────────

    [SkippableFact]
    public void The_macOS_system_volume_is_read_only_and_does_not_ignore_ownership()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "macOS only");

        // The read-only flag is the proof that the flags are read from the right place: the
        // system volume has been sealed read-only since macOS 10.15.
        const uint readOnly = 0x1;
        var flags = UnixFileOwner.MountFlagsOf("/");

        Assert.NotNull(flags);
        Assert.Equal(readOnly, flags.Value & readOnly);
        Assert.False(UnixFileOwner.IgnoresOwnership("/"));
    }

    [SkippableFact]
    public void Linux_has_no_volumes_that_ignore_ownership()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux only");

        Assert.Null(UnixFileOwner.MountFlagsOf("/"));
        Assert.False(UnixFileOwner.IgnoresOwnership("/"));
    }

    private static string Text(uint uid) => uid.ToString(CultureInfo.InvariantCulture);
}
