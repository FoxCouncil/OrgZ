// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.DeviceHelper;
using Grant = OrgZ.Services.DeviceHelper.InstallLocationTrust.Grant;

namespace OrgZ.Tests;

/// <summary>
/// Where a LocalSystem service may run from. An account that can replace the service's
/// executable, add a file beside it, or swap its folder runs code as LocalSystem at the next
/// service start - so the folder must be one only administrators can change.
///
/// The entries below are the real ones: Program Files as Windows ships it, and a build output
/// folder on a data drive.
/// </summary>
public class InstallLocationTrustTests
{
    private const string LocalSystem = "S-1-5-18";
    private const string Administrators = "S-1-5-32-544";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const string Users = "S-1-5-32-545";
    private const string AuthenticatedUsers = "S-1-5-11";
    private const string CreatorOwner = "S-1-3-0";
    private const string SomeUser = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    // The access masks Windows shows as Full control, Modify, Read & execute and Read.
    private const int Full = 0x001F01FF;
    private const int Modify = 0x001301BF;
    private const int ReadExecute = 0x001200A9;
    private const int Read = 0x00120089;

    private static Grant Allow(string sid, int rights, bool inheritOnly = false) => new(sid, rights, Allows: true, inheritOnly);

    private static Grant[] ProgramFiles =>
    [
        Allow(TrustedInstaller, Full),
        Allow(TrustedInstaller, Full, inheritOnly: true),
        Allow(LocalSystem, Modify),
        Allow(LocalSystem, Full, inheritOnly: true),
        Allow(Administrators, Modify),
        Allow(Administrators, Full, inheritOnly: true),
        Allow(Users, ReadExecute),
        Allow(Users, unchecked((int)0xA0000000), inheritOnly: true),
        Allow(CreatorOwner, Full, inheritOnly: true),
    ];

    [Fact]
    public void Program_files_as_windows_ships_it_is_trusted()
    {
        Assert.True(InstallLocationTrust.IsTrusted(TrustedInstaller, ProgramFiles, InstallLocationTrust.ContentRights, out var why));
        Assert.Equal(string.Empty, why);
    }

    [Fact]
    public void A_folder_every_signed_in_user_can_modify_is_not_trusted()
    {
        // A build output folder on a data drive: Authenticated Users inherit Modify.
        Grant[] grants = [Allow(Administrators, Full), Allow(LocalSystem, Full), Allow(AuthenticatedUsers, Modify), Allow(Users, ReadExecute)];

        Assert.False(InstallLocationTrust.IsTrusted(Administrators, grants, InstallLocationTrust.ContentRights, out var why));
        Assert.Contains(AuthenticatedUsers, why);
    }

    [Fact]
    public void A_folder_owned_by_an_ordinary_account_is_not_trusted_whatever_its_entries_say()
    {
        // An owner can rewrite the permissions at will, so today's entries prove nothing.
        Grant[] grants = [Allow(Administrators, Full), Allow(LocalSystem, Full)];

        Assert.False(InstallLocationTrust.IsTrusted(SomeUser, grants, InstallLocationTrust.ContentRights, out var why));
        Assert.Contains(SomeUser, why);
    }

    [Fact]
    public void An_unknown_owner_is_not_trusted()
    {
        Assert.False(InstallLocationTrust.IsTrusted(null, ProgramFiles, InstallLocationTrust.ContentRights, out _));
    }

    [Theory]
    [InlineData(InstallLocationTrust.FileWriteData)]
    [InlineData(InstallLocationTrust.FileAppendData)]
    [InlineData(InstallLocationTrust.DeleteRight)]
    [InlineData(InstallLocationTrust.FileDeleteChild)]
    [InlineData(InstallLocationTrust.WriteDac)]
    [InlineData(InstallLocationTrust.WriteOwner)]
    [InlineData(InstallLocationTrust.GenericWrite)]
    [InlineData(InstallLocationTrust.GenericAll)]
    public void Any_single_right_that_changes_the_contents_is_enough_to_refuse(int right)
    {
        Grant[] grants = [Allow(Administrators, Full), Allow(Users, ReadExecute | right)];

        Assert.False(InstallLocationTrust.IsTrusted(Administrators, grants, InstallLocationTrust.ContentRights, out _));
    }

    [Fact]
    public void Read_only_access_for_everyone_is_fine()
    {
        Grant[] grants = [Allow(Administrators, Full), Allow(Users, ReadExecute), Allow(AuthenticatedUsers, Read)];

        Assert.True(InstallLocationTrust.IsTrusted(Administrators, grants, InstallLocationTrust.ContentRights, out _));
    }

    [Fact]
    public void An_entry_that_only_children_inherit_grants_nothing_on_the_folder_itself()
    {
        Grant[] grants = [Allow(Administrators, Full), Allow(CreatorOwner, Full, inheritOnly: true)];

        Assert.True(InstallLocationTrust.IsTrusted(Administrators, grants, InstallLocationTrust.ContentRights, out _));
    }

    [Fact]
    public void A_deny_entry_can_only_take_access_away()
    {
        Grant[] grants = [Allow(Administrators, Full), new Grant(Users, Full, Allows: false, InheritOnly: false)];

        Assert.True(InstallLocationTrust.IsTrusted(Administrators, grants, InstallLocationTrust.ContentRights, out _));
    }

    [Fact]
    public void A_parent_folder_where_users_may_add_folders_does_not_endanger_the_one_inside_it()
    {
        // The default drive root: every user may create a folder there. That cannot remove or
        // replace a folder that is already there.
        Grant[] driveRoot = [Allow(Administrators, Full), Allow(LocalSystem, Full), Allow(AuthenticatedUsers, InstallLocationTrust.FileAppendData), Allow(Users, ReadExecute)];

        Assert.True(InstallLocationTrust.IsTrusted(LocalSystem, driveRoot, InstallLocationTrust.ReplaceChildRights, out _));
        Assert.False(InstallLocationTrust.IsTrusted(LocalSystem, driveRoot, InstallLocationTrust.ContentRights, out _));
    }

    [Fact]
    public void A_parent_folder_whose_children_users_may_delete_is_not_trusted()
    {
        Grant[] parent = [Allow(Administrators, Full), Allow(Users, Full)];

        Assert.False(InstallLocationTrust.IsTrusted(Administrators, parent, InstallLocationTrust.ReplaceChildRights, out _));
    }

    // ── Against the real filesystem (Windows) ─────────────────

    [SkippableFact]
    public void A_real_program_under_program_files_is_a_trusted_location()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        Skip.IfNot(File.Exists(dotnet), "no dotnet.exe under Program Files on this machine");

        Assert.True(InstallLocationTrust.IsTrustedLocation(dotnet, out var why), why);
    }

    [SkippableFact]
    public void A_program_in_the_users_temp_folder_is_not_a_trusted_location()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        var dir = Directory.CreateTempSubdirectory("orgz-trust-").FullName;
        var exe = Path.Combine(dir, "OrgZ.exe");

        try
        {
            File.WriteAllText(exe, "not a program");

            Assert.False(InstallLocationTrust.IsTrustedLocation(exe, out var why));
            Assert.Contains("installer", why);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_missing_program_file_is_not_a_trusted_location()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.False(InstallLocationTrust.IsTrustedLocation(Path.Combine(Path.GetTempPath(), "orgz-no-such-file.exe"), out _));
    }
}
