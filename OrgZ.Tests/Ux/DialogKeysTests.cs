// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// Enter and Escape in a dialog. Each test opens the real dialog over an owner window the way
/// the app does, presses the key, and reads what the caller of the dialog gets back.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class DialogKeysTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    private sealed record Answer(bool Closed, object? Result);

    /// <summary>
    /// Opens the dialog, runs <paramref name="before"/> on it (typing, focus), presses the key
    /// and reports whether the dialog closed and with what.
    /// </summary>
    private Task<Answer> PressAsync(Func<Window> build, PhysicalKey key, Action<Window>? before = null)
        => _session.WithWindowAsync(() => new Window { Width = 400, Height = 300 }, owner =>
        {
            var dialog = build();
            object? result = null;
            var closed = false;
            _ = dialog.ShowDialog<object?>(owner).ContinueWith(done =>
            {
                result = done.Result;
                closed = true;
            }, TaskScheduler.FromCurrentSynchronizationContext());
            UxSession.Settle();

            before?.Invoke(dialog);
            UxSession.Settle();

            dialog.KeyPressQwerty(key, RawInputModifiers.None);
            UxSession.Settle();

            // A dialog that closed on the key going down is gone before the key comes up.
            var answer = new Answer(closed, result);
            if (!closed)
            {
                dialog.KeyReleaseQwerty(key, RawInputModifiers.None);
                UxSession.Settle();
                answer = new Answer(closed, result);
            }

            if (!closed)
            {
                dialog.Close();
                UxSession.Settle();
            }

            return answer;
        });

    private static T Named<T>(Window window, string name) where T : Control
        => window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    // ── Dialogs that had both keys before: the control for the method above ──

    [Fact]
    public async Task Playlist_name_takes_Enter_and_Escape()
    {
        Assert.Equal(new Answer(true, "Night Drive"), await PressAsync(() => new PlaylistNameDialog("Night Drive"), PhysicalKey.Enter));
        Assert.Equal(new Answer(true, null), await PressAsync(() => new PlaylistNameDialog("Night Drive"), PhysicalKey.Escape));
    }

    [Fact]
    public async Task Rip_options_takes_Enter_and_Escape()
    {
        var entered = await PressAsync(() => new RipOptionsDialog(CdRipOptions.Default), PhysicalKey.Enter);
        Assert.True(entered.Closed);
        Assert.IsType<CdRipOptions>(entered.Result);

        Assert.Equal(new Answer(true, null), await PressAsync(() => new RipOptionsDialog(CdRipOptions.Default), PhysicalKey.Escape));
    }

    // ── Confirm ───────────────────────────────────────────────

    [Fact]
    public async Task Confirm_takes_Enter_as_its_button_and_Escape_as_Cancel()
    {
        Window Build() => new ConfirmDialog("Remove Station", "Remove “Night Drive FM” from your stations?", "Remove");

        Assert.Equal(new Answer(true, true), await PressAsync(Build, PhysicalKey.Enter));
        Assert.Equal(new Answer(true, false), await PressAsync(Build, PhysicalKey.Escape));
    }

    [Fact]
    public async Task A_notice_with_one_button_closes_on_Enter_and_on_Escape()
    {
        Window Build() => new ConfirmDialog("Updates", "OrgZ is up to date.", "OK", showCancel: false);

        Assert.True((await PressAsync(Build, PhysicalKey.Enter)).Closed, "Enter did not close the notice");
        Assert.True((await PressAsync(Build, PhysicalKey.Escape)).Closed, "Escape did not close the notice");
    }

    // ── Settings ──────────────────────────────────────────────

    [Fact]
    public async Task Settings_takes_Enter_as_OK_and_Escape_as_Cancel()
    {
        Window Build() => new SettingsDialog(UxSession.SampleLibrary(), OrgZ.Services.DeviceHelper.DeviceHelperClient.None);

        Assert.Equal(new Answer(true, true), await PressAsync(Build, PhysicalKey.Enter));
        Assert.Equal(new Answer(true, false), await PressAsync(Build, PhysicalKey.Escape));
    }

    // ── Sync settings ─────────────────────────────────────────

    [Fact]
    public async Task Sync_settings_takes_Enter_as_Save_and_Sync_and_Escape_as_Cancel()
    {
        Window Build() => new SyncSettingsDialog("OrgZ iPod", supportsPodcasts: true, supportsAudiobooks: true, supportsPlaylists: true, supportsTrackAdd: true, playlists: [(1, "Night Drive")], current: new SyncPlan());

        var entered = await PressAsync(Build, PhysicalKey.Enter);
        Assert.True(entered.Closed, "Enter did not close the dialog");
        Assert.IsType<SyncPlan>(entered.Result);

        Assert.Equal(new Answer(true, null), await PressAsync(Build, PhysicalKey.Escape));
    }

    // ── Message log ───────────────────────────────────────────

    [Fact]
    public async Task The_message_log_closes_on_Enter_and_on_Escape()
    {
        Window Build() => new MessageLogDialog(["One message", "Another message"]);

        Assert.True((await PressAsync(Build, PhysicalKey.Enter)).Closed, "Enter did not close the log");
        Assert.True((await PressAsync(Build, PhysicalKey.Escape)).Closed, "Escape did not close the log");
    }

    // ── Get Info ──────────────────────────────────────────────

    /// <summary>A real WAV that TagLib can open and tag, as a library track.</summary>
    private MediaItem Track(string name)
    {
        var path = Path.Combine(_session.Root, "library", name + ".wav");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        const int dataBytes = 64;
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
        using (var w = new BinaryWriter(fs))
        {
            w.Write("RIFF"u8.ToArray());
            w.Write(36 + dataBytes);
            w.Write("WAVE"u8.ToArray());
            w.Write("fmt "u8.ToArray());
            w.Write(16);
            w.Write((short)1);
            w.Write((short)2);
            w.Write(44100);
            w.Write(44100 * 4);
            w.Write((short)4);
            w.Write((short)16);
            w.Write("data"u8.ToArray());
            w.Write(dataBytes);
            w.Write(new byte[dataBytes]);
        }

        return new MediaItem
        {
            Id = path,
            Kind = MediaKind.Music,
            Title = name,
            Artist = "Night Drive",
            FilePath = path,
            FileName = name + ".wav",
            Extension = ".wav",
            IsAnalyzed = true,
        };
    }

    private static string? TitleInFile(MediaItem track)
    {
        using var file = TagLib.File.Create(track.FilePath);
        return file.Tag.Title;
    }

    /// <summary>Types a new name into the Name box of the Info tab, with the caret left in it.</summary>
    private static void TypeName(Window dialog, string name)
    {
        dialog.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 1;
        UxSession.Settle();

        var box = Named<TextBox>(dialog, "InfoName");
        box.Focus();
        box.Text = name;
    }

    [Fact]
    public async Task Enter_in_Get_Info_saves_the_edit()
    {
        var track = Track("Downhill");

        var answer = await PressAsync(() => new MediaInfoDialog(track, [track]), PhysicalKey.Enter, dialog => TypeName(dialog, "Uphill"));

        Assert.Equal(new Answer(true, true), answer);
        Assert.Equal("Uphill", track.Title);
        Assert.Equal("Uphill", TitleInFile(track));
    }

    [Fact]
    public async Task Escape_in_Get_Info_drops_the_edit()
    {
        var track = Track("Downhill");

        var answer = await PressAsync(() => new MediaInfoDialog(track, [track]), PhysicalKey.Escape, dialog => TypeName(dialog, "Uphill"));

        Assert.Equal(new Answer(true, false), answer);
        Assert.Equal("Downhill", track.Title);
        Assert.NotEqual("Uphill", TitleInFile(track));
    }

    /// <summary>The Comments box takes several lines: Enter there is a new line, not OK.</summary>
    [Fact]
    public async Task Enter_in_the_Comments_box_of_Get_Info_does_not_close_it()
    {
        var track = Track("Downhill");

        var answer = await PressAsync(() => new MediaInfoDialog(track, [track]), PhysicalKey.Enter, dialog =>
        {
            dialog.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 1;
            UxSession.Settle();
            Named<TextBox>(dialog, "InfoComments").Focus();
        });

        Assert.False(answer.Closed, "Enter in the Comments box closed the dialog");
    }
}
