// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.VisualTree;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// The answer buttons of every dialog are one size. Each dialog is opened as a real window and
/// the width its buttons were laid out at is read back.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class DialogButtonRowTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    /// <summary>
    /// The laid-out width of each button that answers Enter or Escape and has a short label.
    /// A long label ("Save &amp; Sync") gets a wider button and is not counted.
    /// </summary>
    private Task<List<string>> AnswerButtonsAsync(string name, Func<Window> build) => _session.WithWindowAsync(build, window =>
        window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && (b.IsDefault || b.IsCancel) && b.Content is string { Length: <= 6 })
            .Select(b => $"{name} / {b.Content}: {b.Bounds.Width:0}")
            .ToList());

    [Fact]
    public async Task The_answer_buttons_of_every_dialog_are_one_width()
    {
        var library = UxSession.SampleLibrary();
        var dialogs = new (string Name, Func<Window> Build)[]
        {
            ("Confirm", () => new ConfirmDialog("Remove Station", "Remove “Night Drive FM” from your stations?", "Remove")),
            ("Notice", () => new ConfirmDialog("Updates", "OrgZ is up to date.", "OK", showCancel: false)),
            ("Playlist name", () => new PlaylistNameDialog("Night Drive")),
            ("Playlist info", () => new PlaylistInfoDialog()),
            ("AirPlay password", () => new AirPlayPasswordDialog("Living Room")),
            ("Device picker", () => new DevicePickerDialog(["OrgZ iPod", "Shuffle 2G"], "Send to Device", "Choose where these tracks should go.")),
            ("Rip options", () => new RipOptionsDialog(CdRipOptions.Default)),
            ("Burn disc", () => new BurnDiscDialog(["I:"], trackCount: 14, totalLength: TimeSpan.FromMinutes(58), totalDataBytes: 612_000_000, initialTitle: "Night Drive", probeAsync: null)),
            ("Sync settings", () => new SyncSettingsDialog("OrgZ iPod", supportsPodcasts: true, supportsAudiobooks: true, supportsPlaylists: true, supportsTrackAdd: true, playlists: [(1, "Night Drive")], current: new SyncPlan())),
            ("Settings", () => new SettingsDialog(library, OrgZ.Services.DeviceHelper.DeviceHelperClient.None)),
            ("Get Info", () => new MediaInfoDialog(library[2], library)),
            ("Message log", () => new MessageLogDialog(["One message"])),
        };

        var buttons = new List<string>();
        foreach (var (name, build) in dialogs)
        {
            var found = await AnswerButtonsAsync(name, build);
            Assert.True(found.Count > 0, $"{name} has no answer button");
            buttons.AddRange(found);
        }

        var widths = buttons.Select(b => b[(b.LastIndexOf(':') + 2)..]).Distinct().ToList();
        Assert.True(widths.Count == 1, "The answer buttons are not one width:\n" + string.Join("\n", buttons));
    }
}
