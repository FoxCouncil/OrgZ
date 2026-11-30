// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OrgZ.Services.DeviceHelper;
using OrgZ.Services.Podcast;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// What a person chooses in the Settings window is stored, is shown when the window opens
/// again, and is what the rest of the app reads. Each test works the real window: real
/// controls, the real OK button, the real settings file of the session.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class SettingsRoundTripTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    private Task<T> WithSettingsAsync<T>(Func<Window, T> work)
        => _session.WithWindowAsync(() => new SettingsDialog(UxSession.SampleLibrary(), DeviceHelperClient.None), work);

    private static T Control<T>(Window window, string name) where T : Control
        => window.FindControl<T>(name) ?? throw new InvalidOperationException($"Settings has no {typeof(T).Name} named {name}");

    private static void Press(Window window, Func<Button, bool> which)
    {
        window.GetVisualDescendants().OfType<Button>().First(which).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UxSession.Settle();
    }

    /// <summary>The tick boxes of the window, and the lists with the entry each test picks: never the entry a new install shows.</summary>
    private static readonly (string Name, bool Chosen)[] Ticks =
    [
        ("MinimizeToTrayCheck", true),
        ("RememberLastTrackCheck", true),
        ("BadFormatShowCheck", true),
        ("BadFormatNoTitleCheck", false),
        ("BadFormatNoArtistCheck", false),
        ("BadFormatNoYearCheck", false),
        ("BadFormatNoAlbumArtCheck", false),
        ("BadFormatLossyCheck", false),
        ("AutoAdvanceCheck", false),
        ("NormalizeVolumeCheck", true),
        ("BurnCdTextCheck", false),
        ("ServiceKeepSyncCheck", true),
        ("ServiceKeepSharingCheck", true),
        ("ShuffleAlbumRadio", true),
        ("MiniPlayerModeSideBySide", true),
    ];

    private static readonly (string Name, int Chosen)[] Lists =
    [
        ("BufferSizeCombo", 3),
        ("BurnDataFormatCombo", 4),
        ("BurnLossyQualityCombo", 3),
        ("PodcastCheckIntervalCombo", 2),
        ("PodcastNewEpisodeActionCombo", 2),
        ("PodcastKeepCombo", 4),
    ];

    private const string ShareName = "Den Library";
    private const decimal Gap = 3.5m;

    private static Dictionary<string, object?> Read(Window window)
    {
        var shown = new Dictionary<string, object?>();
        foreach (var (name, _) in Ticks)
        {
            shown[name] = Control<ToggleButton>(window, name).IsChecked;
        }
        foreach (var (name, _) in Lists)
        {
            shown[name] = Control<ComboBox>(window, name).SelectedIndex;
        }
        shown["ShareNameInput"] = Control<TextBox>(window, "ShareNameInput").Text;
        shown["BurnAudioGapInput"] = Control<NumericUpDown>(window, "BurnAudioGapInput").Value;
        return shown;
    }

    private static Dictionary<string, object?> Chosen()
    {
        var chosen = new Dictionary<string, object?>();
        foreach (var (name, value) in Ticks)
        {
            chosen[name] = (bool?)value;
        }
        foreach (var (name, value) in Lists)
        {
            chosen[name] = value;
        }
        chosen["ShareNameInput"] = ShareName;
        chosen["BurnAudioGapInput"] = (decimal?)Gap;
        return chosen;
    }

    /// <summary>Makes every choice in the open window. Does not press a button.</summary>
    private static void Choose(Window window)
    {
        foreach (var (name, value) in Ticks)
        {
            Control<ToggleButton>(window, name).IsChecked = value;
        }
        foreach (var (name, value) in Lists)
        {
            Control<ComboBox>(window, name).SelectedIndex = value;
        }
        Control<TextBox>(window, "ShareNameInput").Text = "  " + ShareName + "  ";
        Control<NumericUpDown>(window, "BurnAudioGapInput").Value = Gap;
        UxSession.Settle();
    }

    private Task ChooseAndPressOkAsync() => WithSettingsAsync(window =>
    {
        Choose(window);
        Press(window, b => b.IsDefault);
        return true;
    });

    [Fact]
    public async Task A_new_install_shows_none_of_the_choices_these_tests_make()
    {
        var shown = await WithSettingsAsync(Read);
        var chosen = Chosen();

        // Else a choice that was never stored would look stored.
        Assert.All(chosen.Keys, name => Assert.NotEqual(chosen[name], shown[name]));
    }

    [Fact]
    public async Task Each_choice_is_shown_when_Settings_opens_again()
    {
        await ChooseAndPressOkAsync();

        Assert.Equal(Chosen(), await WithSettingsAsync(Read));
    }

    public static TheoryData<string> EveryControl()
    {
        var names = new TheoryData<string>();
        foreach (var name in Chosen().Keys)
        {
            names.Add(name);
        }
        return names;
    }

    /// <summary>
    /// One choice at a time. With every choice made together, two controls stored under each
    /// other's name would still read back right.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryControl))]
    public async Task One_choice_changes_that_control_and_no_other(string name)
    {
        var fresh = await WithSettingsAsync(Read);
        var chosen = Chosen();

        await WithSettingsAsync(window =>
        {
            switch (chosen[name])
            {
                case bool tick:
                {
                    Control<ToggleButton>(window, name).IsChecked = tick;
                }
                break;

                case int entry:
                {
                    Control<ComboBox>(window, name).SelectedIndex = entry;
                }
                break;

                case decimal seconds:
                {
                    Control<NumericUpDown>(window, name).Value = seconds;
                }
                break;

                case string text:
                {
                    Control<TextBox>(window, name).Text = text;
                }
                break;
            }
            UxSession.Settle();
            Press(window, b => b.IsDefault);
            return true;
        });

        var shown = await WithSettingsAsync(Read);

        Assert.Equal(chosen[name], shown[name]);
        Assert.Equal([name], shown.Keys.Where(control => !Equals(shown[control], fresh[control])).ToList());
    }

    [Fact]
    public async Task Each_choice_is_what_the_rest_of_the_app_reads()
    {
        await ChooseAndPressOkAsync();

        // The readers in the app, where one exists as a function.
        Assert.Equal(PodcastCheckInterval.Week, PodcastSettings.CheckInterval);
        Assert.Equal(PodcastNewEpisodeAction.None, PodcastSettings.NewEpisodeAction);
        Assert.Equal(MiniPlayerMode.SideBySide, Preferences.LoadMiniPlayerMode());

        // The others read the settings store by key, with these keys and these value forms.
        Assert.Equal(PodcastKeepPolicy.Last5, PodcastSettings.Keep);
        Assert.Equal("Extra Large", Settings.Get("OrgZ.StreamingBufferSize", "Medium"));
        Assert.Equal(ShuffleBy.Album, Settings.Get("OrgZ.ShuffleBy", ShuffleBy.Song));
        Assert.False(Settings.Get("OrgZ.AutoAdvance", true));
        Assert.True(Settings.Get("OrgZ.NormalizeVolume", false));
        Assert.True(Settings.Get("OrgZ.MinimizeToTray", false));
        Assert.True(Settings.Get("OrgZ.RememberLastTrack", false));
        Assert.True(Settings.Get("OrgZ.BadFormat.ShowInSidebar", false));
        Assert.False(Settings.Get("OrgZ.BadFormat.NoTitle", true));
        Assert.False(Settings.Get("OrgZ.BadFormat.NoArtist", true));
        Assert.False(Settings.Get("OrgZ.BadFormat.NoYear", true));
        Assert.False(Settings.Get("OrgZ.BadFormat.NoAlbumArt", true));
        Assert.False(Settings.Get("OrgZ.BadFormat.LossyFormats", true));
        Assert.Equal(3.5, Settings.Get("OrgZ.Burn.AudioGapSeconds", 2.0));
        Assert.False(Settings.Get("OrgZ.Burn.CdText", true));
        Assert.Equal("flac", Settings.Get("OrgZ.Burn.DataFormat", "original"));
        Assert.Equal(320, Settings.Get("OrgZ.Burn.LossyQualityKbps", 256));
        Assert.True(Settings.Get("OrgZ.Services.KeepAlive.IPodSync", false));
        Assert.True(Settings.Get("OrgZ.Services.KeepAlive.Sharing", false));

        // The share name is stored without the spaces typed around it.
        Assert.Equal(ShareName, Settings.Get("OrgZ.Services.Sharing.Name", ""));
    }

    [Fact]
    public async Task Each_choice_is_in_the_settings_file_for_the_next_start()
    {
        await ChooseAndPressOkAsync();

        // What a new process would read: the file, not this process's memory.
        var file = File.ReadAllText(Settings.GetSettingsFilePath());
        Assert.Contains("\"OrgZ.StreamingBufferSize\": \"Extra Large\"", file);
        Assert.Contains("\"OrgZ.Podcasts.CheckInterval\": \"week\"", file);
        Assert.Contains("\"OrgZ.MiniPlayer.Mode\": \"SideBySide\"", file);
        Assert.Contains("\"OrgZ.Burn.LossyQualityKbps\": 320", file);
    }

    [Fact]
    public async Task Cancel_stores_no_choice()
    {
        var before = await WithSettingsAsync(Read);

        await WithSettingsAsync(window =>
        {
            Choose(window);
            Press(window, b => b.IsCancel);
            return true;
        });

        Assert.Equal(before, await WithSettingsAsync(Read));
    }

    [Fact]
    public async Task A_stored_value_that_no_list_has_shows_the_entry_of_a_new_install()
    {
        var fresh = await WithSettingsAsync(Read);

        Settings.Set("OrgZ.StreamingBufferSize", "Huge");
        Settings.Set("OrgZ.Burn.DataFormat", "opus");
        Settings.Set("OrgZ.Burn.LossyQualityKbps", 999);
        Settings.Set("OrgZ.Podcasts.CheckInterval", "fortnight");
        Settings.Set("OrgZ.Podcasts.NewEpisodeAction", "some");
        Settings.Set("OrgZ.Podcasts.Keep", "last99");

        var shown = await WithSettingsAsync(Read);

        Assert.All(Lists, list => Assert.Equal(fresh[list.Name], shown[list.Name]));
    }

    [Fact]
    public async Task Reset_then_OK_puts_every_choice_back()
    {
        var fresh = await WithSettingsAsync(Read);
        await ChooseAndPressOkAsync();

        await WithSettingsAsync(window =>
        {
            Control<Button>(window, "ResetSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UxSession.Settle();
            Press(window, b => b.IsDefault);
            return true;
        });

        var shown = await WithSettingsAsync(Read);

        // The session gives the share a name of its own, and Reset removes that too: the
        // name is then the one a new install has, made from the computer's name.
        Assert.Equal(Environment.MachineName + " Library", shown["ShareNameInput"]);
        Assert.All(fresh.Keys.Where(name => name != "ShareNameInput"), name => Assert.Equal(fresh[name], shown[name]));
    }
}
