// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// The gap between burned songs has one setting. What a person chooses in Settings is what
/// the Burn dialog opens with, for every value the Burn dialog itself accepts.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class BurnGapSettingTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    private static NumericUpDown Gap(Window window, string name)
        => window.FindControl<NumericUpDown>(name) ?? throw new InvalidOperationException($"{window.GetType().Name} has no number box named {name}");

    /// <summary>The gap the Burn dialog opens with, and the range it accepts.</summary>
    private Task<(decimal? Value, decimal Minimum, decimal Maximum, decimal Increment)> BurnDialogGapAsync()
        => _session.WithWindowAsync(
            () => new BurnDiscDialog(["I:"], trackCount: 14, totalLength: TimeSpan.FromMinutes(58), totalDataBytes: 612_000_000, initialTitle: "Night Drive", probeAsync: null),
            window =>
            {
                var gap = Gap(window, "GapInput");
                return (gap.Value, gap.Minimum, gap.Maximum, gap.Increment);
            });

    /// <summary>Opens Settings, sets the gap, presses OK. Returns the range Settings accepts.</summary>
    private Task<(decimal Minimum, decimal Maximum, decimal Increment)> ChooseInSettingsAsync(decimal seconds)
        => _session.WithWindowAsync(() => new SettingsDialog(UxSession.SampleLibrary(), OrgZ.Services.DeviceHelper.DeviceHelperClient.None), window =>
        {
            var gap = Gap(window, "BurnAudioGapInput");
            gap.Value = seconds;
            UxSession.Settle();

            window.GetVisualDescendants().OfType<Button>().First(b => b.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UxSession.Settle();
            return (gap.Minimum, gap.Maximum, gap.Increment);
        });

    [Theory]
    [InlineData(0)]
    [InlineData(1.5)]
    [InlineData(5)]
    public async Task The_gap_chosen_in_Settings_is_the_gap_the_Burn_dialog_opens_with(double seconds)
    {
        await ChooseInSettingsAsync((decimal)seconds);

        Assert.Equal((decimal)seconds, (await BurnDialogGapAsync()).Value);
    }

    [Fact]
    public async Task Settings_accepts_the_same_gaps_as_the_Burn_dialog()
    {
        var settings = await ChooseInSettingsAsync(2);
        var burn = await BurnDialogGapAsync();

        Assert.Equal((burn.Minimum, burn.Maximum, burn.Increment), settings);
    }

    /// <summary>A settings file from before this change holds a whole number.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task A_whole_number_from_an_older_settings_file_is_read(int stored)
    {
        Settings.Set("OrgZ.Burn.AudioGapSeconds", stored);

        var shown = await _session.WithWindowAsync(() => new SettingsDialog(UxSession.SampleLibrary(), OrgZ.Services.DeviceHelper.DeviceHelperClient.None), window => Gap(window, "BurnAudioGapInput").Value);

        Assert.Equal(stored, shown);
        Assert.Equal(stored, (await BurnDialogGapAsync()).Value);
    }
}
