// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.DeviceHelper;

namespace OrgZ.Tests;

/// <summary>
/// The ownership rule that decides which client-named paths the LocalSystem service may touch.
/// The filesystem's "who owns this" answer is passed in, so every case runs on any OS and
/// never depends on the ACLs of the machine running the suite.
/// </summary>
public class PrivilegedPathsTests : IDisposable
{
    private const string Owner = "S-1-5-21-1111111111-2222222222-3333333333-1001";
    private const string Stranger = "S-1-5-21-1111111111-2222222222-3333333333-1002";

    private readonly string _root = Directory.CreateTempSubdirectory("orgz-privpaths-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string NewFile(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "x");
        return path;
    }

    // ── No owner recorded ─────────────────────────────────────

    [Fact]
    public void With_no_owner_a_process_running_as_the_user_may_use_any_path()
    {
        // The GUI hosting a share itself, or the UAC disc helper: no privilege boundary exists.
        Assert.True(PrivilegedPaths.DecideWithoutOwner(runningAsLocalSystem: false, out var reason));
        Assert.Equal(string.Empty, reason);
    }

    [Fact]
    public void With_no_owner_the_service_refuses_every_path()
    {
        // An install that ran with nobody logged on. There is no account to compare against,
        // so "the person this service works for" cannot be told from any other local user.
        Assert.False(PrivilegedPaths.DecideWithoutOwner(runningAsLocalSystem: true, out var reason));
        Assert.Equal(PrivilegedPaths.NoOwnerReason, reason);
    }

    [Fact]
    public void The_no_owner_refusal_says_how_to_fix_it()
    {
        Assert.Contains("Settings", PrivilegedPaths.NoOwnerReason);
    }

    // ── Owner recorded ────────────────────────────────────────

    [Fact]
    public void A_file_the_owner_owns_is_allowed()
    {
        var file = NewFile("mine.wav");

        Assert.True(PrivilegedPaths.Decide(file, mayCreate: false, Owner, _ => Owner, out var reason));
        Assert.Equal(string.Empty, reason);
    }

    [Fact]
    public void A_file_somebody_else_owns_is_refused_and_says_who()
    {
        var file = NewFile("theirs.wav");

        Assert.False(PrivilegedPaths.Decide(file, mayCreate: false, Owner, _ => Stranger, out var reason));
        Assert.Contains(Stranger, reason);
    }

    [Fact]
    public void Owner_comparison_ignores_case()
    {
        var file = NewFile("mine.wav");

        Assert.True(PrivilegedPaths.Decide(file, mayCreate: false, Owner.ToLowerInvariant(), _ => Owner, out _));
    }

    [Fact]
    public void A_file_that_does_not_exist_yet_is_judged_by_its_folder()
    {
        string? asked = null;
        var file = Path.Combine(_root, "progress.jsonl");

        Assert.True(PrivilegedPaths.Decide(file, mayCreate: false, Owner, t => { asked = t; return Owner; }, out _));
        Assert.Equal(_root, asked);
    }

    [Fact]
    public void A_file_in_a_folder_that_does_not_exist_is_refused()
    {
        var file = Path.Combine(_root, "nope", "progress.jsonl");

        Assert.False(PrivilegedPaths.Decide(file, mayCreate: false, Owner, _ => Owner, out var reason));
        Assert.Contains("does not exist", reason);
    }

    [Fact]
    public void An_existing_output_folder_is_judged_by_itself_not_its_parent()
    {
        string? asked = null;
        var dir = Directory.CreateDirectory(Path.Combine(_root, "Music")).FullName;

        Assert.True(PrivilegedPaths.Decide(dir, mayCreate: true, Owner, t => { asked = t; return Owner; }, out _));
        Assert.Equal(dir, asked);
    }

    [Fact]
    public void A_nested_output_folder_is_judged_by_the_nearest_folder_that_exists()
    {
        string? asked = null;
        var dir = Path.Combine(_root, "Artist", "Album");

        Assert.True(PrivilegedPaths.Decide(dir, mayCreate: true, Owner, t => { asked = t; return Owner; }, out _));
        Assert.Equal(_root, asked);
    }

    [Fact]
    public void A_nested_output_folder_under_somebody_elses_folder_is_refused()
    {
        var dir = Path.Combine(_root, "Artist", "Album");

        Assert.False(PrivilegedPaths.Decide(dir, mayCreate: true, Owner, _ => Stranger, out var reason));
        Assert.Contains(Stranger, reason);
    }

    [Fact]
    public void An_output_folder_with_a_file_in_its_path_is_refused()
    {
        var file = NewFile("not-a-folder");
        var dir = Path.Combine(file, "Album");

        Assert.False(PrivilegedPaths.Decide(dir, mayCreate: true, Owner, _ => Owner, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relative/path.wav")]
    public void A_missing_or_relative_path_is_refused(string? path)
    {
        Assert.False(PrivilegedPaths.Decide(path, mayCreate: false, Owner, _ => Owner, out var reason));
        Assert.Contains("not rooted", reason);
    }

    [Fact]
    public void An_owner_that_cannot_be_read_is_refused()
    {
        var file = NewFile("mine.wav");

        Assert.False(PrivilegedPaths.Decide(file, mayCreate: false, Owner, _ => null, out var reason));
        Assert.Contains("could not be read", reason);
    }

    [Fact]
    public void A_failing_ownership_lookup_is_refused()
    {
        var file = NewFile("mine.wav");

        Assert.False(PrivilegedPaths.Decide(file, mayCreate: false, Owner, _ => throw new UnauthorizedAccessException(), out var reason));
        Assert.Contains("check failed", reason);
    }
}
