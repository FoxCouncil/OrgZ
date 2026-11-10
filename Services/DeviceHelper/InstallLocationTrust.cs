// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Security.AccessControl;
using System.Security.Principal;
using Serilog;

namespace OrgZ.Services.DeviceHelper;

/// <summary>
/// Decides whether a folder is a safe home for an executable that runs as LocalSystem.
///
/// The background service is this same OrgZ.exe, started by Windows as LocalSystem from wherever
/// it sat when the service was registered. If an ordinary account can replace that file - or add
/// a DLL beside it, or swap the folder for another - then that account runs code as LocalSystem
/// the next time the service starts, with no prompt. Program Files is safe because only
/// administrators can write there. A portable copy in Downloads is not.
///
/// The rule reads the permissions themselves and never compares paths: a custom install folder
/// with administrator-only permissions passes, and a folder under Program Files that was
/// opened up to everyone does not.
/// </summary>
internal static class InstallLocationTrust
{
    private static readonly ILogger _log = Logging.For("InstallLocationTrust");

    /// <summary>One access entry, reduced to what the rule needs.</summary>
    internal readonly record struct Grant(string Sid, int Rights, bool Allows, bool InheritOnly);

    // Access-mask bits from winnt.h, written as numbers: the rule is plain arithmetic over
    // entries that were already read, and is exercised on every OS the test suite runs on.
    internal const int FileWriteData = 0x0002;      // on a folder: add a file
    internal const int FileAppendData = 0x0004;     // on a folder: add a subfolder
    internal const int FileDeleteChild = 0x0040;
    internal const int DeleteRight = 0x00010000;
    internal const int WriteDac = 0x00040000;
    internal const int WriteOwner = 0x00080000;
    internal const int GenericAll = 0x10000000;
    internal const int GenericWrite = 0x40000000;

    /// <summary>
    /// Rights that change what a folder or file CONTAINS: write, add files (a DLL planted beside
    /// the exe), delete, or rewrite the permissions and so grant any of those.
    /// </summary>
    internal const int ContentRights = FileWriteData | FileAppendData | FileDeleteChild | DeleteRight | WriteDac | WriteOwner | GenericAll | GenericWrite;

    /// <summary>
    /// Rights on a PARENT folder that let its holder take a child folder away and put another
    /// in its place. Adding a new sibling is not among them: the default drive root lets every
    /// user create folders, and that harms nothing already there.
    /// </summary>
    internal const int ReplaceChildRights = FileDeleteChild | WriteDac | WriteOwner | GenericAll;

    private const string LocalSystemSid = "S-1-5-18";
    private const string AdministratorsSid = "S-1-5-32-544";
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    /// <summary>Accounts that can already do everything LocalSystem can.</summary>
    internal static bool IsAdministrativeSid(string? sid)
        => string.Equals(sid, LocalSystemSid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(sid, AdministratorsSid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(sid, TrustedInstallerSid, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The rule for one file or folder. Trusted when its owner is administrative (an owner can
    /// always rewrite the permissions) and no other account is allowed any of
    /// <paramref name="dangerousRights"/> on the object itself.
    ///
    /// Inherit-only entries are skipped: they describe what children will get, not what this
    /// object grants. Deny entries are skipped: they can only take access away.
    /// </summary>
    internal static bool IsTrusted(string? ownerSid, IEnumerable<Grant> grants, int dangerousRights, out string why)
    {
        if (!IsAdministrativeSid(ownerSid))
        {
            why = $"owned by {ownerSid ?? "an unknown account"}";
            return false;
        }

        foreach (var grant in grants)
        {
            if (!grant.Allows || grant.InheritOnly || IsAdministrativeSid(grant.Sid))
            {
                continue;
            }

            if ((grant.Rights & dangerousRights) != 0)
            {
                why = $"{grant.Sid} can change it";
                return false;
            }
        }

        why = string.Empty;
        return true;
    }

    /// <summary>
    /// True when <paramref name="exePath"/>, its folder, and every folder above it can only be
    /// changed by administrators. Anything that cannot be read is treated as not trusted.
    /// </summary>
    internal static bool IsTrustedLocation(string? exePath, out string why)
    {
        if (!OperatingSystem.IsWindows())
        {
            why = string.Empty;
            return true;
        }

        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            why = "the program file was not found";
            return false;
        }

        try
        {
            var file = new FileInfo(Path.GetFullPath(exePath));
            if (!IsTrusted(OwnerOf(file.GetAccessControl()), GrantsOf(file.GetAccessControl()), ContentRights, out var detail))
            {
                why = Describe(file.FullName, detail);
                return false;
            }

            // The exe's own folder is held to the content rule: a file added there is loaded by
            // the service. The folders above it only need to keep this one in place.
            var rights = ContentRights;
            for (var directory = file.Directory; directory is not null; directory = directory.Parent)
            {
                var security = directory.GetAccessControl();
                if (!IsTrusted(OwnerOf(security), GrantsOf(security), rights, out detail))
                {
                    why = Describe(directory.FullName, detail);
                    return false;
                }

                rights = ReplaceChildRights;
            }

            why = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Could not read the permissions of {Path}", exePath);
            why = "its permissions could not be read";
            return false;
        }
    }

    private static string Describe(string path, string detail)
    {
        _log.Information("Install location is not administrator-only: {Path} ({Detail})", path, detail);
        return "this copy of OrgZ is in a folder that can be changed without administrator rights. Use the OrgZ installer";
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? OwnerOf(FileSystemSecurity security)
        => (security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<Grant> GrantsOf(FileSystemSecurity security)
    {
        var grants = new List<Grant>();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            grants.Add(new Grant(
                rule.IdentityReference.Value,
                (int)rule.FileSystemRights,
                rule.AccessControlType == AccessControlType.Allow,
                (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0));
        }

        return grants;
    }
}
