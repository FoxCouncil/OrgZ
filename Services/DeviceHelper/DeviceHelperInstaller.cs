// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using Serilog;

namespace OrgZ.Services.DeviceHelper;

/// <summary>
/// Installs (and removes) the privileged device-helper as a real OS service - a macOS
/// LaunchDaemon, a Linux systemd unit, or a Windows service - each running the OrgZ
/// executable with <c>--device-helper</c> as root / LocalSystem at boot. This is the one
/// authorization the whole design costs: approve the install once, and every device read
/// afterward is silent, on every OS. Modelled on how iTunes installs AppleMobileDeviceService.
/// </summary>
public static class DeviceHelperInstaller
{
    private static readonly ILogger _log = Logging.For("DeviceHelperInstaller");

    internal const string MacLabel = "com.foxcouncil.orgz.devicehelper";
    internal const string LinuxUnit = "orgz-devicehelper";
    internal const string WindowsService = "OrgZDeviceHelper";

    internal const string MacPlistPath = $"/Library/LaunchDaemons/{MacLabel}.plist";
    internal const string LinuxUnitPath = $"/etc/systemd/system/{LinuxUnit}.service";

    public sealed record InstallResult(bool Ok, string Detail);

    /// <summary>
    /// Three states, not two. "Installed but stopped" is a real place to be - it's where
    /// you park the service while rebuilding, since a running one holds the executable
    /// open - and a UI that only knows running/not-running cannot offer the way back.
    /// </summary>
    public enum ServiceState
    {
        NotInstalled,
        Stopped,
        Running,
    }

    /// <summary>Path to the OrgZ executable the service should launch in helper mode.</summary>
    private static string ExePath => Environment.ProcessPath
        ?? Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "OrgZ.exe" : "OrgZ");

    public static async Task<InstallResult> InstallAsync()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                return await InstallMacAsync();
            }
            if (OperatingSystem.IsLinux())
            {
                return await InstallLinuxAsync();
            }
            if (OperatingSystem.IsWindows())
            {
                return await InstallWindowsAsync();
            }
            return new(false, "unsupported platform");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Device helper install failed");
            return new(false, ex.Message);
        }
    }

    // ── Command construction (pure - these are what the tests pin) ─────────

    /// <summary>
    /// The LaunchDaemon plist. <paramref name="ownerUid"/> is captured while we are still
    /// the invoking user (pre-elevation) so the root daemon can restrict its socket to
    /// this UID and refuse every other local account.
    /// </summary>
    internal static string MacPlist(string exePath, string dotnetRoot, uint? ownerUid) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
            <key>Label</key><string>{MacLabel}</string>
            <key>ProgramArguments</key>
            <array>
                <string>{exePath}</string>
                <string>--device-helper</string>
            </array>
            <key>EnvironmentVariables</key>
            <dict><key>DOTNET_ROOT</key><string>{dotnetRoot}</string><key>ORGZ_HELPER_OWNER_UID</key><string>{ownerUid}</string></dict>
            <key>RunAtLoad</key><true/>
            <key>KeepAlive</key><true/>
        </dict>
        </plist>
        """;

    /// <summary>
    /// One privileged shell run via osascript → a single macOS auth dialog. It drops the
    /// plist, fixes ownership (launchd refuses a non-root-owned daemon), and boots it.
    /// </summary>
    internal static string MacInstallScript(string stagedPlist) =>
        $"cp '{stagedPlist}' '{MacPlistPath}' && chown root:wheel '{MacPlistPath}' && chmod 644 '{MacPlistPath}' && " +
        $"launchctl bootout system/{MacLabel} 2>/dev/null; launchctl bootstrap system '{MacPlistPath}'";

    internal static string MacUninstallScript() =>
        $"launchctl bootout system/{MacLabel} 2>/dev/null; rm -f '{MacPlistPath}'";

    /// <summary>Unloads the daemon but leaves the plist in place, so Start can boot it again.</summary>
    internal static string MacStopScript() => $"launchctl bootout system/{MacLabel}";

    internal static string MacStartScript() => $"launchctl bootstrap system '{MacPlistPath}'";

    internal static string LinuxUnitFile(string exePath, uint? ownerUid) => $"""
        [Unit]
        Description=OrgZ device helper (privileged iPod identity reads)
        After=multi-user.target

        [Service]
        Type=simple
        ExecStart={SystemdExecArgument(exePath)} --device-helper
        Environment=ORGZ_HELPER_OWNER_UID={ownerUid}
        Restart=on-failure
        User=root

        [Install]
        WantedBy=multi-user.target
        """;

    /// <summary>
    /// One argument of an <c>ExecStart=</c> line. systemd splits the line on whitespace, expands
    /// <c>%</c> specifiers and <c>$</c> variables, and reads <c>;</c> as a command separator, so a
    /// path such as <c>/home/a b/OrgZ</c> written bare starts <c>/home/a</c>.
    ///
    /// A path with none of those characters is returned unchanged.
    /// </summary>
    internal static string SystemdExecArgument(string value)
    {
        var escaped = value.Replace("%", "%%", StringComparison.Ordinal).Replace("$", "$$", StringComparison.Ordinal);

        if (escaped.AsSpan().IndexOfAny(" \t\"'\\;") < 0)
        {
            return escaped;
        }

        return "\"" + escaped.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    internal static string LinuxInstallScript(string stagedUnit) =>
        $"cp '{stagedUnit}' '{LinuxUnitPath}' && systemctl daemon-reload && systemctl enable --now {LinuxUnit}.service";

    internal static string LinuxUninstallScript() =>
        $"systemctl disable --now {LinuxUnit}.service; rm -f '{LinuxUnitPath}'; systemctl daemon-reload";

    internal static string LinuxStopScript() => $"systemctl stop {LinuxUnit}.service";

    internal static string LinuxStartScript() => $"systemctl start {LinuxUnit}.service";

    internal const string FirewallMdnsRule = "OrgZ mDNS";
    internal const string FirewallShareRule = "OrgZ Library Share";

    /// <summary>
    /// The two inbound allowances library sharing needs. Without them the firewall
    /// silently drops both the browse query (UDP 5353) and the stream connect (TCP), so a
    /// share is undiscoverable and unplayable from any other machine while working
    /// perfectly on its own - nothing logs anywhere on either end.
    ///
    /// The mDNS rule is scoped to the exe: the advertiser owns a real in-process socket.
    /// The share rule is port-only, deliberately - the HTTP server is HttpListener, whose
    /// traffic terminates in kernel http.sys, and a rule scoped to OrgZ.exe never matches
    /// a kernel-owned socket.
    ///
    /// Both rules admit the local subnet only. Discovery and sharing are for computers on the
    /// same network; without the scope, a computer with a public address accepted both from
    /// anywhere.
    ///
    /// Delete-then-add ('&' so a missing rule doesn't stop the add): netsh happily stacks
    /// a second rule under the same name, so a reinstall would accrete rules forever.
    /// </summary>
    internal static string WindowsFirewallCommands(string exePath) =>
        $"netsh advfirewall firewall delete rule name=\"{FirewallMdnsRule}\" & " +
        $"netsh advfirewall firewall add rule name=\"{FirewallMdnsRule}\" dir=in action=allow protocol=UDP localport=5353 remoteip=localsubnet program=\"{exePath}\" & " +
        $"netsh advfirewall firewall delete rule name=\"{FirewallShareRule}\" & " +
        $"netsh advfirewall firewall add rule name=\"{FirewallShareRule}\" dir=in action=allow protocol=TCP localport={Sharing.ShareServiceOps.DefaultPort} remoteip=localsubnet";

    internal static string WindowsFirewallRemoveCommands() =>
        $"netsh advfirewall firewall delete rule name=\"{FirewallMdnsRule}\" & " +
        $"netsh advfirewall firewall delete rule name=\"{FirewallShareRule}\"";

    /// <summary>
    /// Registers the service WITHOUT starting it. The installer path uses this and then
    /// starts separately, because starting inside the MSI's own install sequence races the
    /// file copy: the service comes up against a half-committed directory and dies with
    /// 1067 (observed intermittently in the VM). Starting afterwards, with a retry, is the
    /// difference between "usually works" and "works".
    ///
    /// The firewall rules ride in front on '&': their failures never gate the sc chain,
    /// and cmd's exit code stays the last sc command's.
    /// </summary>
    /// <summary>
    /// The account this helper is being installed for, as a SID string, or null when it cannot
    /// be established.
    ///
    /// This is the Windows counterpart of the unix installer's owner UID, and it is what the
    /// daemon's pipe ACL and caller check are enforced against. Returns null for the machine
    /// accounts: if the install hook happens to run as LocalSystem there is no human behind it
    /// to record, and stamping SYSTEM would lock out the very user who just installed OrgZ.
    /// Null means "no owner recorded". The pipe ACL and the caller check still let any
    /// authenticated caller connect, so device identity reads keep working, but every op that
    /// takes a path is refused (<see cref="PrivilegedPaths.DecideWithoutOwner"/>).
    /// </summary>
    internal static string? WindowsOwnerSid()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var sid = identity.User;
            if (sid is null)
            {
                return null;
            }

            // LocalSystem, LocalService, NetworkService - nobody is BEHIND this process, so
            // its own SID is the wrong answer twice over: stamping SYSTEM as the owner locks
            // out the human who just installed OrgZ, and recording nothing leaves the helper
            // fail-open to any authenticated caller.
            //
            // The common case, not an edge one: the MSI's install hook runs NoImpersonate
            // (scripts/msi-elevate-hooks.ps1), so every machine-wide install lands here. Ask the
            // session instead of the token.
            if (sid.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalSystemSid)
                || sid.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalServiceSid)
                || sid.IsWellKnown(System.Security.Principal.WellKnownSidType.NetworkServiceSid))
            {
                var consoleSid = WindowsConsoleUserSid();
                if (consoleSid is not null)
                {
                    _log.Information("Install is running as a machine account; recording the console user {Sid} as the device helper's owner", consoleSid);
                    return consoleSid;
                }

                // Unattended or nobody logged in - no owner to record. The service then refuses
                // every op that takes a path (PrivilegedPaths.DecideWithoutOwner) until it is
                // installed again by a logged-on user; identity reads still work.
                _log.Warning("Install is running as a machine account with no console user; the device helper will refuse disc, sync and sharing jobs until it is installed again from Settings");
                return null;
            }

            return sid.Value;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Could not determine the installing user's SID");
            return null;
        }
    }

    /// <summary>
    /// The SID of the user signed in at the physical console, or null when there isn't one.
    ///
    /// Used only when the installer itself is a machine account. WTS is asked for the user
    /// NAME rather than a token on purpose: <c>WTSQueryUserToken</c> would need SE_TCB_NAME
    /// and hand back a handle to own and close, while the name translates to a SID through
    /// plain managed code. LocalSystem can read this without any privilege adjustment.
    /// </summary>
    internal static string? WindowsConsoleUserSid()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var session = WtsNativeMethods.WTSGetActiveConsoleSessionId();

            // 0xFFFFFFFF means no session is attached to the console - the machine is at the
            // lock screen with nobody logged in, or this is a headless/RDP-only box.
            if (session == 0xFFFFFFFF)
            {
                return null;
            }

            var user = WtsQuery(session, WtsNativeMethods.WtsInfoClass.WTSUserName);
            if (string.IsNullOrWhiteSpace(user))
            {
                return null;
            }

            var domain = WtsQuery(session, WtsNativeMethods.WtsInfoClass.WTSDomainName);
            var account = string.IsNullOrWhiteSpace(domain) ? user : $@"{domain}\{user}";

            var identifier = (System.Security.Principal.SecurityIdentifier)
                new System.Security.Principal.NTAccount(account).Translate(typeof(System.Security.Principal.SecurityIdentifier));

            return identifier.Value;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Could not determine the console user's SID");
            return null;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? WtsQuery(uint session, WtsNativeMethods.WtsInfoClass info)
    {
        var buffer = IntPtr.Zero;

        try
        {
            if (!WtsNativeMethods.WTSQuerySessionInformationW(IntPtr.Zero, session, info, out buffer, out _))
            {
                return null;
            }

            return System.Runtime.InteropServices.Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                WtsNativeMethods.WTSFreeMemory(buffer);
            }
        }
    }

    /// <summary>
    /// Records the owner SID in the service's own environment. A Windows service has no
    /// equivalent of launchd's EnvironmentVariables or systemd's Environment=, but the SCM
    /// reads a REG_MULTI_SZ <c>Environment</c> value under the service key and applies it,
    /// which is how this reaches <c>ORGZ_HELPER_OWNER_SID</c> in the daemon process.
    /// Empty when there is no owner to record, so the chain stays valid either way.
    /// </summary>
    private static string WindowsOwnerEnvironmentCommand()
    {
        var sid = WindowsOwnerSid();
        if (sid is null)
        {
            return string.Empty;
        }

        return $" && reg add \"HKLM\\SYSTEM\\CurrentControlSet\\Services\\{WindowsService}\" /v Environment /t REG_MULTI_SZ /d \"ORGZ_HELPER_OWNER_SID={sid}\" /f";
    }

    internal static string WindowsCreateArguments(string exePath) =>
        $"/c {WindowsFirewallCommands(exePath)} & " +
        $"sc create {WindowsService} binPath= \"\\\"{exePath}\\\" --device-helper\" start= auto DisplayName= \"OrgZ Device Helper\" " +
        $"&& sc description {WindowsService} \"Privileged iPod identity reads for OrgZ.\"" +
        WindowsOwnerEnvironmentCommand();

    /// <summary>
    /// <c>sc create</c> needs the space after each '='; binPath is quoted so the
    /// <c>--device-helper</c> argument rides along inside it. start=auto so the service
    /// survives reboots, the way AppleMobileDeviceService does.
    /// </summary>
    internal static string WindowsInstallArguments(string exePath) =>
        $"/c {WindowsFirewallCommands(exePath)} & " +
        $"sc create {WindowsService} binPath= \"\\\"{exePath}\\\" --device-helper\" start= auto DisplayName= \"OrgZ Device Helper\" " +
        $"&& sc description {WindowsService} \"Privileged iPod identity reads for OrgZ.\"" +
        WindowsOwnerEnvironmentCommand() +
        $" && sc start {WindowsService}";

    // '&' not '&&': delete must run even when the service was already stopped. Firewall
    // deletes first, so the chain's exit code is still sc delete's.
    internal static string WindowsUninstallArguments() => $"/c {WindowsFirewallRemoveCommands()} & sc stop {WindowsService} & sc delete {WindowsService}";

    internal static string WindowsStopArguments() => $"/c sc stop {WindowsService}";

    internal static string WindowsStartArguments() => $"/c sc start {WindowsService}";

    // ── macOS: LaunchDaemon in /Library/LaunchDaemons, loaded via launchctl bootstrap ──
    private static async Task<InstallResult> InstallMacAsync()
    {
        var dotnetRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        var staged = StageForElevation($"{MacLabel}.plist", MacPlist(ExePath, dotnetRoot, PeerCredentials.CurrentUid()));

        try
        {
            return await RunElevatedMacAsync(MacInstallScript(staged), "OrgZ needs to install its device helper so it can read iPods without asking each time.");
        }
        finally
        {
            DiscardStaged(staged);
        }
    }

    // ── Linux: systemd unit in /etc/systemd/system, enabled + started via systemctl ──
    private static async Task<InstallResult> InstallLinuxAsync()
    {
        var staged = StageForElevation($"{LinuxUnit}.service", LinuxUnitFile(ExePath, PeerCredentials.CurrentUid()));

        try
        {
            // pkexec surfaces the polkit auth dialog on a desktop session; fall back to sudo -n.
            return await RunElevatedLinuxAsync(LinuxInstallScript(staged));
        }
        finally
        {
            DiscardStaged(staged);
        }
    }

    /// <summary>
    /// Writes a file that a ROOT script is about to copy into a system location, inside a new
    /// directory only this user can enter (mkdtemp, mode 0700 on unix).
    ///
    /// The file used to sit at a fixed name directly in the shared temp directory. Another
    /// local account could create that name first, keep it writable, and rewrite it while the
    /// authentication dialog was open - and root would then install their unit, not ours.
    /// </summary>
    internal static string StageForElevation(string fileName, string contents)
    {
        var directory = Directory.CreateTempSubdirectory("orgz-helper-").FullName;
        var path = Path.Combine(directory, fileName);
        File.WriteAllText(path, contents);
        return path;
    }

    private static void DiscardStaged(string stagedPath)
    {
        try
        {
            if (Path.GetDirectoryName(stagedPath) is { Length: > 0 } directory)
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Could not remove the staged install file {Path}", stagedPath);
        }
    }

    // ── Windows: a LocalSystem service via sc.exe, created under a UAC elevation ──
    private static Task<InstallResult> InstallWindowsAsync()
    {
        if (!WindowsInstallLocationAllowed(ExePath, out var why))
        {
            return Task.FromResult(new InstallResult(false, why));
        }

        return RunElevatedWindowsAsync("cmd.exe", WindowsInstallArguments(ExePath));
    }

    /// <summary>
    /// Whether the service may be registered to run from where this executable sits.
    ///
    /// Release builds require a folder only administrators can change
    /// (<see cref="InstallLocationTrust"/>): a LocalSystem service started from a user-writable
    /// folder hands LocalSystem to whoever can replace the file. Debug builds skip the check,
    /// because a development machine runs its service straight from the build output.
    /// </summary>
    internal static bool WindowsInstallLocationAllowed(string exePath, out string why)
    {
#if DEBUG
        why = string.Empty;
        return true;
#else
        return InstallLocationTrust.IsTrustedLocation(exePath, out why);
#endif
    }

    public static async Task<InstallResult> UninstallAsync()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                return await RunElevatedMacAsync(MacUninstallScript(), "OrgZ is removing its device helper.");
            }
            if (OperatingSystem.IsLinux())
            {
                return await RunElevatedLinuxAsync(LinuxUninstallScript());
            }
            if (OperatingSystem.IsWindows())
            {
                return await RunElevatedWindowsAsync("cmd.exe", WindowsUninstallArguments());
            }
            return new(false, "unsupported platform");
        }
        catch (Exception ex)
        {
            return new(false, ex.Message);
        }
    }

    /// <summary>
    /// Stops the service without removing it. This is the escape hatch for developing
    /// against an installed helper: a running service holds the OrgZ executable open, so
    /// a rebuild fails on a file lock until it's parked.
    /// </summary>
    public static async Task<InstallResult> StopAsync()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                return await RunElevatedMacAsync(MacStopScript(), "OrgZ is stopping its device helper.");
            }
            if (OperatingSystem.IsLinux())
            {
                return await RunElevatedLinuxAsync(LinuxStopScript());
            }
            if (OperatingSystem.IsWindows())
            {
                return await RunElevatedWindowsAsync("cmd.exe", WindowsStopArguments());
            }
            return new(false, "unsupported platform");
        }
        catch (Exception ex)
        {
            return new(false, ex.Message);
        }
    }

    /// <summary>Starts an already-installed service back up.</summary>
    public static async Task<InstallResult> StartAsync()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                return await RunElevatedMacAsync(MacStartScript(), "OrgZ is starting its device helper.");
            }
            if (OperatingSystem.IsLinux())
            {
                return await RunElevatedLinuxAsync(LinuxStartScript());
            }
            if (OperatingSystem.IsWindows())
            {
                return await RunElevatedWindowsAsync("cmd.exe", WindowsStartArguments());
            }
            return new(false, "unsupported platform");
        }
        catch (Exception ex)
        {
            return new(false, ex.Message);
        }
    }

    // ── Already-elevated paths (the PerMachine MSI's install hooks) ───────

    /// <summary>
    /// How long a SINGLE <c>sc</c> chain may take before we give up. Velopack terminates the
    /// after-install and before-uninstall callbacks at 30 s and the update callbacks at 15 s,
    /// and a half-run <c>sc</c> chain is worse than none - so stop well inside that.
    ///
    /// This is per command, not per hook: the start path retries, so a generous per-command
    /// timeout multiplies. <see cref="HookBudget"/> caps the whole hook.
    /// </summary>
    internal static readonly TimeSpan HookTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The wall-clock ceiling for everything one hook does. Velopack kills the callback at
    /// 30 s (15 s for update hooks) and a killed hook leaves the service in whatever state
    /// the chain reached; giving up at 25 s means we always get to log what happened.
    /// </summary>
    internal static readonly TimeSpan HookBudget = TimeSpan.FromSeconds(25);

    /// <summary>
    /// Update hooks get half the budget of install hooks, because Velopack allows them half
    /// the time. Stopping the service is the only thing that has to happen inside one.
    /// </summary>
    internal static readonly TimeSpan UpdateHookBudget = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Registers the service from a process that ALREADY holds administrator rights -
    /// the PerMachine MSI's post-install hook. Same commands as <see cref="InstallAsync"/>
    /// but run directly rather than through a "runas" ShellExecute: raising UAC inside an
    /// installer that the user already elevated would be a second prompt for nothing, and
    /// a prompt is not something a fast callback can wait on anyway.
    /// </summary>
    public static async Task<InstallResult> InstallElevatedAsync()
    {
        var deadline = DateTime.UtcNow + HookBudget;

        var created = await RunShellAsync(WindowsCreateArguments(ExePath));
        if (!created.Ok)
        {
            return created;
        }

        // Start separately and CONFIRM it stayed up. `sc start` returns the moment the
        // service reports RUNNING, so a service that dies a second later still looks like
        // a successful start - which is exactly how a broken install passes its own test.
        return await StartAndVerifyAsync(deadline);
    }

    /// <summary>
    /// Starts the service and verifies it is still running a moment later, retrying a few
    /// times. The MSI is still committing files when the install hook runs, so an early
    /// start can come up against a half-written directory and exit 1067; a retry a couple
    /// of seconds later finds a settled install.
    ///
    /// Every attempt is checked against the hook's overall deadline first. Three unbounded
    /// attempts can outlast Velopack's 30 s kill, and a hook killed mid-retry reports
    /// nothing at all - the one outcome that leaves no trace of why the service is missing.
    /// </summary>
    private static async Task<InstallResult> StartAndVerifyAsync(DateTime deadline)
    {
        InstallResult last = new(false, "not attempted");

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            // One attempt costs a start plus two 2 s settles; don't begin one we can't finish.
            var remaining = deadline - DateTime.UtcNow;
            if (remaining < HookTimeout + TimeSpan.FromSeconds(4))
            {
                _log.Warning("Out of hook time after {Attempt} attempt(s); leaving the start to the next boot", attempt - 1);
                break;
            }

            last = await RunShellAsync(WindowsStartArguments());

            // Give it long enough to fall over if it is going to.
            await Task.Delay(TimeSpan.FromSeconds(2));

            if (await QueryStateAsync() == ServiceState.Running)
            {
                _log.Information("Device helper service running (attempt {Attempt})", attempt);
                return new(true, "ok");
            }

            _log.Warning("Service did not stay running (attempt {Attempt}/3); retrying", attempt);
            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        // start=auto, so a service that won't start now will be tried again at boot - by
        // which point the install has certainly settled. Report the failure, don't fail
        // the installation over it.
        return new(false, $"service was registered but would not stay running ({last.Detail})");
    }

    /// <summary>
    /// Stops the service from an already-elevated updater, and waits until it is really
    /// stopped rather than merely asked to stop.
    ///
    /// This is what makes an in-place update possible at all on Windows. The service runs
    /// the SAME OrgZ.exe the update is about to replace, out of Program Files, so while it
    /// is running that file is held open and Velopack's apply either fails or leaves a
    /// half-swapped install. <c>sc stop</c> returns on STOP_PENDING, so returning there
    /// would just move the race a few milliseconds later - hence the poll.
    /// </summary>
    public static async Task<InstallResult> StopElevatedAsync()
    {
        var deadline = DateTime.UtcNow + UpdateHookBudget;

        var stopped = await RunShellAsync(WindowsStopArguments());

        while (DateTime.UtcNow < deadline)
        {
            var state = await QueryStateAsync();
            if (state is ServiceState.Stopped or ServiceState.NotInstalled)
            {
                _log.Information("Device helper service stopped for update");
                return new(true, "ok");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(400));
        }

        // Report it, but never fail an update over it: Velopack's own retry and the
        // post-update start below both still have a chance to sort it out.
        _log.Warning("Device helper service did not stop within {Seconds:0}s ({Detail})", UpdateHookBudget.TotalSeconds, stopped.Detail);
        return new(false, $"still running after {UpdateHookBudget.TotalSeconds:0}s ({stopped.Detail})");
    }

    /// <summary>
    /// Starts the service again after an update replaced its executable. Best effort by
    /// design: the service is start=auto, so the worst case is that it comes back at the
    /// next boot rather than immediately.
    /// </summary>
    public static Task<InstallResult> StartElevatedAsync()
        => RunShellAsync(WindowsStartArguments());

    /// <summary>
    /// Creates Velopack's <c>packages</c> staging directory, which it otherwise creates
    /// lazily on first launch.
    ///
    /// That lazy creation is fatal for a PerMachine install: the directory sits under
    /// Program Files, so the first person to open OrgZ crashes with
    /// UnauthorizedAccessException out of <c>VelopackApp.Run()</c> unless they happen to be
    /// an administrator. An admin launching once "fixes" it for everyone afterwards, which
    /// is precisely why it survives testing on a developer's machine and breaks for a user.
    ///
    /// Made here, elevated, at install time. No ACL widening: Velopack only needs the
    /// directory to EXIST at startup, and the update path that writes into it elevates.
    /// </summary>
    internal static string PackagesDirFor(string exePath)
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(exePath) ?? ".", "..", "packages"));

    public static void EnsurePackagesDirectoryElevated()
    {
        try
        {
            var dir = PackagesDirFor(ExePath);
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
                _log.Information("Created Velopack packages directory {Dir}", dir);
            }
        }
        catch (Exception ex)
        {
            // Never fail an install over this; it only costs the first-launch crash back.
            _log.Warning(ex, "Could not pre-create the packages directory");
        }
    }

    /// <summary>
    /// Removes the service from an already-elevated uninstaller. Uninstalling OrgZ must
    /// never leave a LocalSystem service behind pointing at an executable that no longer
    /// exists - it would fail to start forever and sit in services.msc as litter.
    /// </summary>
    public static Task<InstallResult> UninstallElevatedAsync()
        => RunShellAsync(WindowsUninstallArguments());

    private static async Task<InstallResult> RunShellAsync(string arguments)
    {
        // cmd.exe with a chained command line: ArgumentList would quote the '&&' chain
        // into a single literal argument, so this is one of the rare correct uses of
        // ProcessStartInfo.Arguments.
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        try
        {
            using var p = Process.Start(psi);
            if (p == null)
            {
                return new(false, "failed to start cmd.exe");
            }

            // Drain both pipes concurrently, then wait for exit. Waiting first deadlocks:
            // a child that fills a redirected pipe blocks on write, never exits, and the
            // timeout below then reports a FAILED install for a service that actually
            // registered fine.
            var stdoutTask = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = p.StandardError.ReadToEndAsync(CancellationToken.None);

            using var cts = new CancellationTokenSource(HookTimeout);
            try
            {
                await p.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                return new(false, $"timed out after {HookTimeout.TotalSeconds:0}s");
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            _log.Information("service command exited {Code}: {Out} {Err}", p.ExitCode, stdout.Trim(), stderr.Trim());

            return p.ExitCode == 0 ? new(true, "ok") : new(false, $"exited {p.ExitCode}: {stderr.Trim()}{stdout.Trim()}");
        }
        catch (Exception ex)
        {
            return new(false, ex.Message);
        }
    }

    // ── State ─────────────────────────────────────────────────

    /// <summary>
    /// Asks the OS what it thinks of the service. Deliberately not the socket ping the
    /// GUI uses elsewhere: a ping can only ever say "answering" or "not answering", which
    /// collapses "stopped" and "never installed" into one useless state.
    /// </summary>
    public static async Task<ServiceState> QueryStateAsync()
    {
        // The same switch that keeps the screenshot harness and the window tests off the
        // machine-wide pipe: without it a window rendered for a screenshot or a test shows
        // whatever service the computer it runs on happens to have.
        if (DeviceHelperClient.OfflineForScreenshots)
        {
            return ServiceState.NotInstalled;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                var (code, stdout, _) = await CaptureAsync("sc.exe", ["query", WindowsService]);
                return ParseWindowsQuery(code, stdout);
            }
            if (OperatingSystem.IsLinux())
            {
                if (!File.Exists(LinuxUnitPath))
                {
                    return ServiceState.NotInstalled;
                }

                var (_, stdout, _) = await CaptureAsync("/usr/bin/systemctl", ["is-active", $"{LinuxUnit}.service"]);
                return ParseLinuxIsActive(stdout);
            }
            if (OperatingSystem.IsMacOS())
            {
                if (!File.Exists(MacPlistPath))
                {
                    return ServiceState.NotInstalled;
                }

                // launchctl print exits non-zero for a label that isn't bootstrapped.
                var (code, _, _) = await CaptureAsync("/bin/launchctl", ["print", $"system/{MacLabel}"]);
                return code == 0 ? ServiceState.Running : ServiceState.Stopped;
            }
        }
        catch (Exception ex)
        {
            // A missing sc.exe / systemctl tells us nothing, so claim nothing.
            _log.Debug(ex, "Service state query failed");
        }

        return ServiceState.NotInstalled;
    }

    /// <summary>
    /// Reads <c>sc query</c>. A non-zero exit is the "service does not exist" path
    /// (1060), so it means not installed rather than a state we failed to read.
    /// </summary>
    internal static ServiceState ParseWindowsQuery(int exitCode, string stdout)
    {
        if (exitCode != 0)
        {
            return ServiceState.NotInstalled;
        }

        foreach (var line in stdout.Split('\n'))
        {
            if (!line.Contains("STATE", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // A service on its way up is treated as running: the user asked for it, and
            // offering Start again would be a no-op that looks like a failure.
            return line.Contains("RUNNING", StringComparison.OrdinalIgnoreCase) || line.Contains("START_PENDING", StringComparison.OrdinalIgnoreCase)
                ? ServiceState.Running
                : ServiceState.Stopped;
        }

        // Installed enough to answer, but no STATE line we understood.
        return ServiceState.Stopped;
    }

    /// <summary>Reads <c>systemctl is-active</c> for a unit file we already know exists.</summary>
    internal static ServiceState ParseLinuxIsActive(string stdout)
    {
        var text = stdout.Trim();
        return text is "active" or "activating" ? ServiceState.Running : ServiceState.Stopped;
    }

    /// <summary>What the Services tab says, and which buttons that implies.</summary>
    internal static string DescribeState(ServiceState state) => state switch
    {
        ServiceState.Running => "Installed and running",
        ServiceState.Stopped => "Installed, stopped",
        _ => "Not installed",
    };

    private static async Task<(int ExitCode, string StdOut, string StdErr)> CaptureAsync(string fileName, string[] args)
    {
        var psi = new ProcessStartInfo { FileName = fileName, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi);
        if (p == null)
        {
            return (-1, string.Empty, $"failed to start {fileName}");
        }

        // Both pipes drain concurrently: reading stdout to end while stderr's buffer fills
        // deadlocks a chatty child (same shape as RunShellAsync's fix).
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await stdoutTask, await stderrTask);
    }

    private static async Task<InstallResult> RunElevatedMacAsync(string shellScript, string prompt)
    {
        // osascript's "with administrator privileges" shows the one Touch-ID/password dialog
        // and runs the script as root. Escape embedded quotes for the AppleScript string.
        var escaped = shellScript.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var appleScript = $"do shell script \"{escaped}\" with prompt \"{prompt}\" with administrator privileges";
        return await RunAsync("/usr/bin/osascript", ["-e", appleScript]);
    }

    private static async Task<InstallResult> RunElevatedLinuxAsync(string shellScript)
    {
        if (await RunAsync("/usr/bin/pkexec", ["/bin/sh", "-c", shellScript]) is { Ok: true } ok)
        {
            return ok;
        }
        return await RunAsync("/usr/bin/sudo", ["-n", "/bin/sh", "-c", shellScript]);
    }

    private static async Task<InstallResult> RunElevatedWindowsAsync(string fileName, string args)
    {
        // ShellExecute verb "runas" is the UAC elevation gesture.
        var psi = new ProcessStartInfo { FileName = fileName, Arguments = args, UseShellExecute = true, Verb = "runas", CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        try
        {
            using var p = Process.Start(psi);
            if (p == null)
            {
                return new(false, "failed to start elevated process");
            }
            await p.WaitForExitAsync();
            return p.ExitCode == 0 ? new(true, "ok") : new(false, $"exited {p.ExitCode}");
        }
        catch (Exception ex)
        {
            return new(false, ex.Message);   // includes the user cancelling the UAC prompt
        }
    }

    private static async Task<InstallResult> RunAsync(string fileName, string[] args)
    {
        var (code, stdout, stderr) = await CaptureAsync(fileName, args);
        _log.Information("{File} exited {Code}: {Out} {Err}", fileName, code, stdout.Trim(), stderr.Trim());

        return code == 0 ? new(true, "ok") : new(false, string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
    }
}
