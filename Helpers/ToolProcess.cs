// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.ComponentModel;
using System.Diagnostics;

namespace OrgZ.Helpers;

/// <summary>
/// Runs a command-line tool to its end and returns what it wrote, with a time limit that holds.
///
/// The usual two lines - read the output to its end, then wait for the exit with a timeout - do
/// not have a time limit: the read returns only when the tool closes its output, so a tool
/// that hangs (a keychain that waits for a prompt nobody sees, a disk tool on a dead drive)
/// holds the caller for as long as it lives. Here both pipes are read while the tool runs,
/// and the wait is the only thing the caller is held by.
/// </summary>
internal static class ToolProcess
{
    /// <summary>How long the output is waited for after the tool is gone. A child of the tool can hold the pipe open.</summary>
    private static readonly TimeSpan PipeGrace = TimeSpan.FromSeconds(2);

    internal readonly record struct Result(bool Started, bool TimedOut, int ExitCode, string Output, string Error)
    {
        /// <summary>The tool ran, ended in time, and reported success.</summary>
        public bool Ok => Started && !TimedOut && ExitCode == 0;
    }

    public static Result Run(string fileName, IEnumerable<string> arguments, TimeSpan limit, string? stdin = null)
    {
        var info = new ProcessStartInfo(fileName);
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return Run(info, limit, stdin);
    }

    /// <summary>
    /// Runs the tool that <paramref name="info"/> names. The redirection fields of
    /// <paramref name="info"/> are set here. A tool that is not installed is not an error to
    /// throw: the result says it did not start.
    /// </summary>
    public static Result Run(ProcessStartInfo info, TimeSpan limit, string? stdin = null)
    {
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.RedirectStandardInput = stdin is not null;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;

        Process? process;
        try
        {
            process = Process.Start(info);
        }
        catch (Win32Exception ex)
        {
            return new Result(Started: false, TimedOut: false, ExitCode: -1, Output: string.Empty, Error: ex.Message);
        }

        if (process is null)
        {
            return new Result(Started: false, TimedOut: false, ExitCode: -1, Output: string.Empty, Error: string.Empty);
        }

        using (process)
        {
            // Both pipes are read while the tool runs: one that fills blocks the tool.
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();

            if (stdin is not null)
            {
                try
                {
                    process.StandardInput.Write(stdin);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // The tool ended before it read its input. Its exit code says why.
                }
            }

            var timedOut = !process.WaitForExit(limit);
            if (timedOut)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // It ended between the wait and the kill, or the system refused. There is no more to do.
                }
            }

            try
            {
                Task.WaitAll([output, error], PipeGrace);
            }
            catch (AggregateException)
            {
                // A pipe that broke gives no text; the exit code is still the answer.
            }

            return new Result(
                Started: true,
                TimedOut: timedOut,
                ExitCode: timedOut ? -1 : process.ExitCode,
                Output: output.IsCompletedSuccessfully ? output.Result : string.Empty,
                Error: error.IsCompletedSuccessfully ? error.Result : string.Empty);
        }
    }
}
