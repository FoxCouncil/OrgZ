// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using Serilog;

namespace OrgZ.Services;

/// <summary>
/// "Safely remove" on Linux, without root.
///
/// A mounted device (an iPod, a player): every mounted partition of its disk is unmounted
/// with <c>udisksctl unmount</c>, then the disk is powered off with <c>udisksctl power-off</c>.
/// udisks2 is what mounted it under <c>/media/$USER</c>, and it lets the user of the active
/// session undo that. The power-off sends the device its eject command, which is when an
/// iPod shows "OK to disconnect"; a disk that cannot be powered off is still unmounted, and
/// that is the part that keeps the data safe.
///
/// A disc drive (a device node such as <c>/dev/sr0</c>): <c>eject</c>, which opens the tray.
/// </summary>
internal static class LinuxEject
{
    private static readonly ILogger _log = Logging.For("LinuxEject");

    /// <summary>One external command of an eject. A step that is not required may fail.</summary>
    internal sealed record Step(string Program, IReadOnlyList<string> Arguments, bool Required);

    /// <summary>
    /// The mounted filesystems as (mount point, source) from the text of
    /// <c>/proc/self/mountinfo</c>. A line reads
    /// <c>id parent major:minor root mountpoint options... - fstype source superoptions</c>.
    /// </summary>
    internal static List<(string MountPoint, string Source)> Mounts(string mountInfo)
    {
        var mounts = new List<(string, string)>();

        foreach (var line in mountInfo.Split('\n'))
        {
            var dash = line.IndexOf(" - ", StringComparison.Ordinal);
            if (dash < 0)
            {
                continue;
            }

            var head = line[..dash].Split(' ');
            var tail = line[(dash + 3)..].Split(' ');
            if (head.Length < 5 || tail.Length < 2)
            {
                continue;
            }

            mounts.Add((Unescape(head[4]), Unescape(tail[1])));
        }

        return mounts;
    }

    /// <summary>mountinfo writes a space, tab, newline and backslash as a backslash and three octal digits.</summary>
    internal static string Unescape(string field)
    {
        if (!field.Contains('\\'))
        {
            return field;
        }

        var text = new System.Text.StringBuilder(field.Length);
        for (var i = 0; i < field.Length; i++)
        {
            if (field[i] == '\\' && i + 3 < field.Length
                && field[i + 1] is >= '0' and <= '3' && field[i + 2] is >= '0' and <= '7' && field[i + 3] is >= '0' and <= '7')
            {
                text.Append((char)(((field[i + 1] - '0') << 6) | ((field[i + 2] - '0') << 3) | (field[i + 3] - '0')));
                i += 3;
            }
            else
            {
                text.Append(field[i]);
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// The whole disk a block device belongs to, from the kernel's own record: a partition's
    /// entry under <c>/sys/class/block</c> holds a file named <c>partition</c> and lies inside
    /// its disk's folder. Null when the kernel has no such entry.
    /// </summary>
    internal static string? WholeDiskFromSysfs(string device, string sysClassBlock = "/sys/class/block")
    {
        try
        {
            var entry = Path.Combine(sysClassBlock, Path.GetFileName(device));
            if (!Directory.Exists(entry))
            {
                return null;
            }

            if (!File.Exists(Path.Combine(entry, "partition")))
            {
                return device;
            }

            var real = new DirectoryInfo(entry).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? entry;
            var disk = Path.GetFileName(Path.GetDirectoryName(real.TrimEnd('/')));
            return string.IsNullOrEmpty(disk) ? null : "/dev/" + disk;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The whole disk by the kernel's naming rules, for when sysfs has no answer:
    /// <c>sdb2</c> is on <c>sdb</c>; a disk whose own name ends in a digit takes a <c>p</c>
    /// before the partition number (<c>mmcblk0p1</c>, <c>nvme0n1p2</c>, <c>loop3p1</c>).
    /// </summary>
    internal static string WholeDiskByName(string device)
    {
        var name = Path.GetFileName(device);
        var folder = device[..^name.Length];

        var digits = name.Length;
        while (digits > 0 && char.IsAsciiDigit(name[digits - 1]))
        {
            digits--;
        }

        if (digits == name.Length || digits == 0)
        {
            return device;
        }

        if (name[digits - 1] == 'p' && digits >= 2 && char.IsAsciiDigit(name[digits - 2]))
        {
            return folder + name[..(digits - 1)];
        }

        // sd, vd, hd and xvd disks are lettered; a digit after the letters is a partition.
        foreach (var lettered in (string[])["sd", "vd", "hd", "xvd"])
        {
            if (name.StartsWith(lettered, StringComparison.Ordinal) && name[lettered.Length..digits].All(char.IsAsciiLetter) && digits > lettered.Length)
            {
                return folder + name[..digits];
            }
        }

        return device;
    }

    /// <summary>
    /// The commands that eject <paramref name="target"/>, or the reason there are none.
    /// </summary>
    internal static (List<Step>? Steps, string? Error) Plan(string target, string mountInfo, Func<string, string> wholeDiskOf)
    {
        var path = target.Length > 1 ? target.TrimEnd('/') : target;

        // A device node: a disc drive.
        if (path.StartsWith("/dev/", StringComparison.Ordinal))
        {
            return ([new Step("eject", [path], Required: true)], null);
        }

        var mounts = Mounts(mountInfo);

        // The last entry wins: a later mount on the same point covers an earlier one.
        var mount = mounts.LastOrDefault(m => m.MountPoint == path);
        if (mount.Source is null)
        {
            return (null, "it is not mounted");
        }

        if (!mount.Source.StartsWith("/dev/", StringComparison.Ordinal))
        {
            return (null, $"{mount.Source} is not a removable device");
        }

        var disk = wholeDiskOf(mount.Source);

        // Every mounted partition of the disk goes, or the power-off is refused as busy.
        var partitions = mounts
            .Where(m => m.Source.StartsWith("/dev/", StringComparison.Ordinal) && wholeDiskOf(m.Source) == disk)
            .Select(m => m.Source)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var steps = partitions.Select(p => new Step("udisksctl", ["unmount", "-b", p], Required: true)).ToList();
        steps.Add(new Step("udisksctl", ["power-off", "-b", disk], Required: false));
        return (steps, null);
    }

    /// <summary>
    /// Ejects <paramref name="target"/>: a mount point or a disc drive's device node.
    /// <paramref name="mountInfoPath"/> and <paramref name="programFolder"/> exist for tests,
    /// which have no device to mount and stand in their own programs.
    /// </summary>
    internal static bool Eject(string target, out string? error, string mountInfoPath = "/proc/self/mountinfo", string? programFolder = null)
    {
        string mountInfo;
        try
        {
            mountInfo = File.ReadAllText(mountInfoPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"the mount table could not be read: {ex.Message}";
            return false;
        }

        var (steps, reason) = Plan(target, mountInfo, device => WholeDiskFromSysfs(device) ?? WholeDiskByName(device));
        if (steps is null)
        {
            error = reason;
            return false;
        }

        foreach (var step in steps)
        {
            var (ok, output) = Run(step, programFolder);
            if (ok)
            {
                continue;
            }

            if (step.Required)
            {
                error = output;
                return false;
            }

            _log.Warning("{Program} {Arguments} failed, the device is unmounted but still powered: {Output}", step.Program, string.Join(' ', step.Arguments), output);
        }

        error = null;
        return true;
    }

    private static (bool Ok, string Output) Run(Step step, string? programFolder)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = programFolder is null ? step.Program : Path.Combine(programFolder, step.Program),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in step.Arguments)
            {
                psi.ArgumentList.Add(argument);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return (false, $"{step.Program} did not start");
            }

            // Both pipes are read while the program runs: one that fills blocks the program.
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30_000))
            {
                process.Kill(entireProcessTree: true);
                return (false, $"{step.Program} did not finish in 30 seconds");
            }

            if (process.ExitCode == 0)
            {
                return (true, string.Empty);
            }

            var said = stderr.Result.Trim();
            if (said.Length == 0)
            {
                said = stdout.Result.Trim();
            }

            return (false, said.Length > 0 ? said : $"{step.Program} failed with exit code {process.ExitCode}");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The program is not on this computer.
            return (false, step.Program == "udisksctl" ? "udisksctl is not installed (package udisks2)" : $"{step.Program} is not installed");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return (false, ex.Message);
        }
    }
}
