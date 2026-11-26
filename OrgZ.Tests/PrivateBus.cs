// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;

namespace OrgZ.Tests;

/// <summary>
/// A D-Bus message bus of the test's own: a real <c>dbus-daemon</c> on a socket in a temp
/// folder. What OrgZ puts on a bus (its media-keys service, its single-instance name) is then
/// tested through the real daemon, without the desktop's session bus and without meeting an
/// OrgZ that runs on it.
/// </summary>
internal sealed class PrivateBus : IDisposable
{
    private readonly Process _daemon;
    private readonly string _folder;

    /// <summary>The address a client connects to.</summary>
    public string Address { get; }

    private PrivateBus(Process daemon, string folder, string address)
    {
        _daemon = daemon;
        _folder = folder;
        Address = address;
    }

    /// <summary>Starts a bus, or skips the test where there is no daemon to start (not Linux, or not installed).</summary>
    public static PrivateBus StartOrSkip()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "OrgZ uses D-Bus on Linux only.");

        // A socket path has a short length limit, so the folder name is short.
        var folder = Path.Combine(Path.GetTempPath(), "orgz-bus-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);

        var info = new ProcessStartInfo("dbus-daemon")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add("--session");
        info.ArgumentList.Add("--nofork");
        info.ArgumentList.Add("--print-address=1");
        info.ArgumentList.Add("--address=unix:path=" + Path.Combine(folder, "bus"));

        Process? daemon = null;
        try
        {
            daemon = Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Not installed.
        }

        if (daemon is null)
        {
            TestTemp.Delete(folder);
            Skip.If(true, "dbus-daemon is not installed on this system.");
        }

        // The daemon prints its address when it listens.
        var line = daemon!.StandardOutput.ReadLineAsync();
        if (!line.Wait(TimeSpan.FromSeconds(10)) || string.IsNullOrWhiteSpace(line.Result))
        {
            var why = daemon.HasExited ? daemon.StandardError.ReadToEnd() : "no address in 10 seconds";
            try
            {
                daemon.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            daemon.Dispose();
            TestTemp.Delete(folder);
            throw new InvalidOperationException("dbus-daemon did not start: " + why);
        }

        return new PrivateBus(daemon, folder, line.Result!.Trim());
    }

    public void Dispose()
    {
        try
        {
            _daemon.Kill(entireProcessTree: true);
            _daemon.WaitForExit(5000);
        }
        catch (InvalidOperationException)
        {
            // It ended already.
        }

        _daemon.Dispose();
        TestTemp.Delete(_folder);
    }
}
