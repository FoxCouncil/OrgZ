// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Text;

namespace OrgZ.Tests;

/// <summary>
/// OrgZ once read two settings that no window could set: they asked libVLC to open its own
/// visualizer window, and one of them moved FLAC playback off the bit-exact path. A settings
/// file that still holds them must change nothing, and the proof is that the built program
/// holds neither their names nor the libVLC option they set.
/// </summary>
public class NoHiddenVisualizerSettingTests
{
    /// <summary>True when the built program holds <paramref name="text"/> as a string in its code.</summary>
    private static bool ProgramHolds(string text)
    {
        var program = File.ReadAllBytes(typeof(App).Assembly.Location);

        // .NET keeps string literals as UTF-16.
        return program.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text)) >= 0;
    }

    [Fact]
    public void The_search_finds_a_setting_that_the_program_does_read()
    {
        // Guards the test below: a search that finds nothing proves nothing.
        Assert.True(ProgramHolds("OrgZ.Radio.Country"));
    }

    [Theory]
    [InlineData("OrgZ.Visualizer")]
    [InlineData("audio-visual")]
    public void The_program_holds_no_trace_of_the_visualizer_settings(string text)
    {
        Assert.False(ProgramHolds(text), $"The built program still holds \"{text}\"");
    }
}
