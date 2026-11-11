// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Text;
using OrgZ.Services.AudioOutput.AirPlay;

namespace OrgZ.Tests;

/// <summary>
/// A released build must have no way to write AirPlay traffic to disk. The developer capture
/// is switched on by an environment variable; the proof that a released build cannot be
/// switched is that the variable's name is not in the built program at all.
/// </summary>
public class ReleaseBuildHoldsNoWireDumpTests
{
    private const string Variable = "ORGZ_RTSP_DUMP";

    /// <summary>True when the built program holds <paramref name="text"/> as a string in its code.</summary>
    private static bool ProgramHolds(string text)
    {
        var program = File.ReadAllBytes(typeof(RtspClient).Assembly.Location);

        // .NET keeps string literals as UTF-16.
        return program.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text)) >= 0;
    }

    [Fact]
    public void The_search_finds_a_string_that_is_in_the_program()
    {
        // Guards the test below: a search that finds nothing proves nothing.
        Assert.True(ProgramHolds("ORGZ_HELPER_OWNER_UID"));
    }

    [SkippableFact]
    public void A_released_build_does_not_know_the_capture_variable()
    {
#if DEBUG
        Skip.If(true, "Developer build: the capture is meant to be here");
#endif
        Assert.False(ProgramHolds(Variable));
    }

    [SkippableFact]
    public void A_developer_build_keeps_the_capture()
    {
#if !DEBUG
        Skip.If(true, "Released build");
#endif
        Assert.True(ProgramHolds(Variable));
    }
}
