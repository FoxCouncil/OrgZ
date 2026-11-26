// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using OrgZ.Helpers;

namespace OrgZ.Tests;

/// <summary>
/// The tool runner against real programs of the system the test runs on: the shell, and
/// <c>sort</c>, which every one of the three has.
/// </summary>
public class ToolProcessTests
{
    /// <summary>Runs one line of the system's shell.</summary>
    private static ToolProcess.Result Shell(string windows, string unix, TimeSpan limit, string? stdin = null)
        => OperatingSystem.IsWindows()
            ? ToolProcess.Run(new ProcessStartInfo("cmd.exe", "/d /c \"" + windows + "\""), limit, stdin)
            : ToolProcess.Run("/bin/sh", ["-c", unix], limit, stdin);

    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(30);

    [Fact]
    public void The_text_a_tool_writes_and_its_exit_code_come_back()
    {
        var result = Shell("echo hello", "echo hello", Plenty);

        Assert.True(result.Ok);
        Assert.Equal("hello", result.Output.Trim());
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void A_tool_that_fails_gives_its_exit_code_and_its_error_text()
    {
        var result = Shell("echo oops 1>&2 & exit /b 3", "echo oops 1>&2; exit 3", Plenty);

        Assert.False(result.Ok);
        Assert.True(result.Started);
        Assert.False(result.TimedOut);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal("oops", result.Error.Trim());
    }

    [Fact]
    public void The_input_reaches_the_tool()
    {
        var result = ToolProcess.Run("sort", [], Plenty, stdin: "pear\napple\n");

        Assert.True(result.Ok);
        Assert.Equal(["apple", "pear"], result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    [Fact]
    public void A_tool_that_hangs_with_its_output_open_is_stopped_at_the_limit()
    {
        var clock = Stopwatch.StartNew();

        // Writes a line, then stays alive for 30 seconds with the pipe open.
        var result = Shell("echo started & ping -n 30 127.0.0.1 > nul", "echo started; sleep 30", TimeSpan.FromSeconds(1));

        Assert.True(result.TimedOut);
        Assert.False(result.Ok);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"The caller was held for {clock.Elapsed.TotalSeconds:0.0} s by a limit of 1 s");
        Assert.Equal("started", result.Output.Trim());
    }

    [Fact]
    public void A_tool_that_writes_a_megabyte_of_errors_before_its_answer_is_not_blocked()
    {
        // More than a pipe holds. A caller that reads the output first never reads the errors, and the tool stops there.
        var result = OperatingSystem.IsWindows()
            ? ToolProcess.Run("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", "[Console]::Error.Write('x' * 1000000); [Console]::Out.Write('done')"], Plenty)
            : ToolProcess.Run("/bin/sh", ["-c", "head -c 1000000 /dev/zero | tr '\\0' x 1>&2; printf done"], Plenty);

        Assert.True(result.Ok);
        Assert.Equal("done", result.Output);
        Assert.Equal(1_000_000, result.Error.Length);
    }

    [Fact]
    public void A_tool_that_is_not_installed_did_not_start()
    {
        var result = ToolProcess.Run("orgz-no-such-tool-" + Guid.NewGuid().ToString("N"), ["--version"], Plenty);

        Assert.False(result.Started);
        Assert.False(result.Ok);
    }

    [Fact]
    public void A_tool_that_ends_before_it_reads_its_input_still_gives_its_result()
    {
        // 2 MB of input for a tool that reads none of it: the write meets a closed pipe.
        var result = Shell("exit /b 4", "exit 4", Plenty, stdin: new string('x', 2_000_000));

        Assert.True(result.Started);
        Assert.Equal(4, result.ExitCode);
    }
}
