// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using Serilog;

namespace OrgZ.Services.DeviceHelper;

/// <summary>
/// Decides whether a path a CLIENT named may be touched by the privileged daemon.
///
/// Every op that takes a path from the wire is a candidate arbitrary-file primitive: the
/// daemon runs as LocalSystem or root, so "write the progress file here" becomes "overwrite
/// any file on the machine" and "serve this library database" becomes "read any file on the
/// machine" unless something says otherwise. This is that something.
///
/// The rule is ownership, not a path allowlist. A path allowlist has to be kept in step with
/// every feature that adds a directory, and it says nothing about symlinks or junctions
/// pointing out of it. Asking the filesystem who owns the target answers the question that
/// actually matters - "could the caller have written here themselves?" - and if they could,
/// letting the daemon write there grants them nothing they did not already have.
/// </summary>
internal static class PrivilegedPaths
{
    private static readonly ILogger _log = Logging.For("PrivilegedPaths");

    /// <summary>
    /// True when <paramref name="path"/> may be read or written on a client's behalf.
    ///
    /// For a file that must already exist the file's own owner is checked; for one the daemon
    /// is about to create, the containing directory's is, since that is what governs whether
    /// the caller could have created it unaided.
    ///
    /// Fails CLOSED whenever an owner is recorded and the target is owned by somebody else, and
    /// whenever the process is the privileged service with no owner recorded at all
    /// (<see cref="DecideWithoutOwner"/>). The rule is the same on every OS: the recorded owner
    /// is a SID on Windows and a UID on macOS and Linux.
    /// </summary>
    internal static bool MayUse(string? path, out string reason) => MayUse(path, mayCreate: false, out reason);

    /// <summary>
    /// <see cref="MayUse(string?, out string)"/> for a DIRECTORY the daemon may have to create,
    /// possibly several levels deep (a rip's Artist\Album output folder). The nearest directory
    /// that already exists is the one whose owner is checked, since that is where the first new
    /// folder is made.
    /// </summary>
    internal static bool MayUse(string? path, bool mayCreate, out string reason)
    {
        reason = string.Empty;

        if (!OperatingSystem.IsWindows())
        {
            // The daemon accepts a connection from its owner only, but the owner is an ordinary
            // account and the daemon is root. A path the owner names is still held to what the
            // owner could do alone.
            if (UnixOwnerUid() is not uint uid)
            {
                return DecideWithoutOwner(IsPrivilegedService, out reason);
            }

            return Decide(path, mayCreate, uid.ToString(CultureInfo.InvariantCulture), target => UnixFileOwner.OwnerTextOf(target, uid), out reason);
        }

        var owner = Environment.GetEnvironmentVariable("ORGZ_HELPER_OWNER_SID");
        if (string.IsNullOrWhiteSpace(owner))
        {
            return DecideWithoutOwner(IsPrivilegedService, out reason);
        }

        return Decide(path, mayCreate, owner, OwnerSidOf, out reason);
    }

    /// <summary>Shown when the service has nobody to compare a path's owner against.</summary>
    internal const string NoOwnerReason = "the background service has no recorded owner - install it again from Settings";

    /// <summary>The account the installer recorded for the macOS or Linux daemon, or null when it recorded none.</summary>
    internal static uint? UnixOwnerUid()
        => uint.TryParse(Environment.GetEnvironmentVariable("ORGZ_HELPER_OWNER_UID"), NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ? uid : null;

    /// <summary>
    /// True when this process is the installed background service: LocalSystem on Windows, the
    /// root daemon on macOS and Linux. Any other process acts as the person who started it.
    /// </summary>
    internal static bool IsPrivilegedService => _privilegedService.Value;

    /// <summary>
    /// The macOS and Linux half of <see cref="IsPrivilegedService"/>. Root alone does not decide
    /// it: a person who starts the app as root is still only themselves. The daemon is root AND
    /// was started in daemon mode.
    /// </summary>
    internal static bool IsUnixDaemon(uint effectiveUid, IReadOnlyList<string> commandLine)
        => effectiveUid == 0 && commandLine.Contains(DeviceHelperDaemon.ArgSwitch, StringComparer.Ordinal);

    // Decided once: the account a process runs as does not change.
    private static readonly Lazy<bool> _privilegedService = new(() =>
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                return IsUnixDaemon(UnixFileOwner.EffectiveUid(), Environment.GetCommandLineArgs());
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Could not read the process identity; treating it as the root daemon");
                return true;
            }
        }

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.IsSystem;
        }
        catch (Exception ex)
        {
            // Cannot tell who we are. Treat it as the privileged case: refusing a path costs a
            // retry, allowing one as LocalSystem costs the machine.
            _log.Warning(ex, "Could not read the process identity; treating it as LocalSystem");
            return true;
        }
    });

    /// <summary>
    /// The answer when NO owner was recorded, which depends on who is asking.
    ///
    /// A process running as the user - the GUI hosting a share itself, the UAC-elevated disc
    /// helper - has no privilege boundary to guard, so every path is allowed and callers keep
    /// whatever validation they already had.
    ///
    /// The service with no owner is the other case: an install that ran with nobody logged on.
    /// There is no account to compare a path's owner against, so there is no way to tell the
    /// person the service works for from any other local user. Every path is refused. Ops that
    /// take no path (device identity reads) are not affected.
    /// </summary>
    internal static bool DecideWithoutOwner(bool privilegedService, out string reason)
    {
        if (privilegedService)
        {
            reason = NoOwnerReason;
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// The decision itself, with the recorded owner and the filesystem's answer to "who owns
    /// this" passed in, so the rule is testable on any OS without touching a real ACL.
    /// </summary>
    internal static bool Decide(string? path, bool mayCreate, string ownerSid, Func<string, string?> ownerOf, out string reason)
    {
        reason = string.Empty;

        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
        {
            reason = "path is not rooted";
            return false;
        }

        try
        {
            var full = Path.GetFullPath(path);
            var target = mayCreate
                ? NearestExistingDirectory(full)
                : File.Exists(full) ? full : Path.GetDirectoryName(full);

            if (string.IsNullOrEmpty(target) || !Directory.Exists(target) && !File.Exists(target))
            {
                reason = "path does not exist";
                return false;
            }

            var sid = ownerOf(target);
            if (sid is null)
            {
                reason = "owner could not be read";
                return false;
            }

            // The owner themselves, or a path the caller could not have written anyway because
            // it belongs to an administrator - the latter is the case worth refusing loudly.
            if (!string.Equals(sid, ownerSid, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"owned by {sid}, not the helper's owner";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Could not decide ownership of {Path}", path);
            reason = "ownership check failed";
            return false;
        }
    }

    /// <summary>
    /// The first directory at or above <paramref name="full"/> that exists, or null when a FILE
    /// sits where a folder has to go - that path can never become the directory it names.
    /// </summary>
    private static string? NearestExistingDirectory(string full)
    {
        var current = full;
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
            {
                return current;
            }

            if (File.Exists(current))
            {
                return null;
            }

            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    /// <summary>Logs and returns false when a client-named path is refused, so callers stay one line.</summary>
    internal static bool Refuse(string op, string? path, out string message) => Refuse(op, path, mayCreate: false, out message);

    /// <inheritdoc cref="Refuse(string, string?, out string)"/>
    internal static bool Refuse(string op, string? path, bool mayCreate, out string message)
    {
        if (MayUse(path, mayCreate, out var reason))
        {
            message = string.Empty;
            return false;
        }

        message = $"{op}: refusing path {path} ({reason})";
        _log.Warning("Refusing {Op} path {Path}: {Reason}", op, path, reason);
        return true;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static string? OwnerSidOf(string target)
    {
        var owner = Directory.Exists(target)
            ? new DirectoryInfo(target).GetAccessControl().GetOwner(typeof(SecurityIdentifier))
            : new FileInfo(target).GetAccessControl().GetOwner(typeof(SecurityIdentifier));

        return (owner as SecurityIdentifier)?.Value;
    }
}
