// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Globalization;
using OrgZ.Services.DeviceHelper;
using OrgZ.Services.Sharing;

namespace OrgZ.Tests;

/// <summary>
/// The owner rule on macOS and Linux, reached the way the daemon reaches it: the account it
/// works for is in <c>ORGZ_HELPER_OWNER_UID</c>, and every job asks <see cref="PrivilegedPaths"/>
/// or <see cref="PrivilegedFile"/> with nothing passed in. <see cref="UnixFileOwnerTests"/>
/// covers the parts; these cover that the parts are connected.
///
/// The variable belongs to the whole process, so the class runs in a collection that runs alone.
/// </summary>
[Collection(ServiceOpsCollection.Name)]
public class UnixOwnerRuleInUseTests : IDisposable
{
    private const string Variable = "ORGZ_HELPER_OWNER_UID";

    private readonly string? _before = Environment.GetEnvironmentVariable(Variable);
    private readonly string _root = Directory.CreateTempSubdirectory("orgz-unixrule-").FullName;

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Variable, _before);

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static uint Me => UnixFileOwner.EffectiveUid();

    private static void WorkFor(uint? account)
        => Environment.SetEnvironmentVariable(Variable, account?.ToString(CultureInfo.InvariantCulture));

    private string NewFile(string name, string content = "keep me")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static void UnixOnly()
    {
        Skip.If(OperatingSystem.IsWindows(), "macOS and Linux only");
        Skip.If(Me == 0, "Needs an ordinary account");
    }

    // ── Paths a job names ─────────────────────────────────────

    [SkippableFact]
    public void A_daemon_working_for_this_account_may_use_this_accounts_file()
    {
        UnixOnly();
        WorkFor(Me);

        Assert.True(PrivilegedPaths.MayUse(NewFile("song.mp3"), out var reason));
        Assert.Equal(string.Empty, reason);
    }

    [SkippableFact]
    public void A_daemon_working_for_another_account_may_not_use_this_accounts_file()
    {
        UnixOnly();
        WorkFor(Me + 1);

        Assert.False(PrivilegedPaths.MayUse(NewFile("song.mp3"), out var reason));
        Assert.Contains($"owned by {Me}", reason);
    }

    [SkippableFact]
    public void A_daemon_may_not_use_a_root_file_its_owner_names()
    {
        UnixOnly();
        WorkFor(Me);

        Assert.False(PrivilegedPaths.MayUse("/etc/passwd", out var reason));
        Assert.Contains("owned by 0", reason);
    }

    [SkippableFact]
    public void A_refusal_names_the_job_and_the_path()
    {
        UnixOnly();
        WorkFor(Me);

        Assert.True(PrivilegedPaths.Refuse("sync-run track", "/etc/passwd", out var message));
        Assert.Contains("sync-run track", message);
        Assert.Contains("/etc/passwd", message);
    }

    [SkippableFact]
    public void A_daemon_may_not_make_a_rip_folder_under_a_root_folder()
    {
        UnixOnly();
        WorkFor(Me);

        Assert.False(PrivilegedPaths.MayUse("/etc/orgz-rip/Artist/Album", mayCreate: true, out _));
        Assert.True(PrivilegedPaths.MayUse(Path.Combine(_root, "Artist", "Album"), mayCreate: true, out _));
    }

    [SkippableFact]
    public void With_no_account_recorded_a_process_that_is_not_the_daemon_may_use_any_path()
    {
        UnixOnly();
        WorkFor(null);

        // The app itself, hosting a share or ripping a disc as the person who started it.
        Assert.True(PrivilegedPaths.MayUse("/etc/passwd", out _));
    }

    // ── What the share puts on the network ────────────────────

    [SkippableFact]
    public void A_share_does_not_serve_a_file_that_is_not_its_owners()
    {
        UnixOnly();
        WorkFor(Me);

        // A library database row can name any file. This is the one the audit found leaving
        // the computer: a row that names a root-owned file, served by a root daemon.
        Assert.False(LibraryShareServer.IsShareable("/etc/passwd"));
        Assert.True(LibraryShareServer.IsShareable(NewFile("track.flac")));
    }

    // ── The progress file a job writes ────────────────────────

    [SkippableFact]
    public void A_daemon_does_not_make_the_progress_file()
    {
        UnixOnly();
        WorkFor(Me);
        var path = Path.Combine(_root, "absent.jsonl");

        Assert.Throws<UnauthorizedAccessException>(() => PrivilegedFile.CreateForWrite(path));

        Assert.False(File.Exists(path));
    }

    [SkippableFact]
    public void A_daemon_writes_the_progress_file_the_client_made()
    {
        UnixOnly();
        WorkFor(Me);
        var path = Path.Combine(_root, "progress.jsonl");

        PrivilegedFile.EnsureExists(path);
        using (var stream = PrivilegedFile.CreateForWrite(path))
        {
            stream.Write("event"u8);
        }

        Assert.Equal("event", File.ReadAllText(path));
    }

    [SkippableFact]
    public void A_daemon_working_for_another_account_does_not_empty_this_accounts_file()
    {
        UnixOnly();
        WorkFor(Me + 1);
        var path = NewFile("mine.jsonl");

        Assert.Throws<UnauthorizedAccessException>(() => PrivilegedFile.CreateForWrite(path));

        Assert.Equal("keep me", File.ReadAllText(path));
    }

    [SkippableFact]
    public void A_daemon_does_not_write_through_a_link_to_a_file_that_is_not_its_owners()
    {
        UnixOnly();
        WorkFor(Me + 1);
        var real = NewFile("real.txt");
        var link = Path.Combine(_root, "progress-link.jsonl");
        File.CreateSymbolicLink(link, real);

        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => PrivilegedFile.CreateForWrite(link));
            Assert.Equal("keep me", File.ReadAllText(real));
        }
        finally
        {
            File.Delete(link);
        }
    }

    [SkippableFact]
    public void With_no_account_recorded_the_app_makes_its_own_progress_file()
    {
        UnixOnly();
        WorkFor(null);
        var path = Path.Combine(_root, "in-process.jsonl");

        using (var stream = PrivilegedFile.CreateForWrite(path))
        {
            stream.Write("event"u8);
        }

        Assert.Equal("event", File.ReadAllText(path));
    }
}
