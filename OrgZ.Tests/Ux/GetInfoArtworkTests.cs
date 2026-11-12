// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// An artwork change in Get Info is an edit like the others: Cancel leaves the file as it
/// was, OK and Previous/Next store it. Each test opens the real dialog on a real audio file
/// and reads the result back from that file.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class GetInfoArtworkTests : IDisposable
{
    private readonly UxSession _session = new();

    public void Dispose() => _session.Dispose();

    private static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static byte[] TinyJpeg() => Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AKp//2Q==");

    /// <summary>A real WAV that TagLib can open and tag, as a library track.</summary>
    private MediaItem Track(string name, byte[]? art = null)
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

        if (art is not null)
        {
            Assert.True(AlbumArtWriter.SetArtwork(path, art, AlbumArtWriter.MimeTypeFor(art)!).Ok);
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

    private string Image(string name, byte[] data)
    {
        var path = Path.Combine(_session.Root, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    /// <summary>The picture stored in the file, or null.</summary>
    private static byte[]? ArtIn(MediaItem track) => AlbumArtWriter.ReadArtwork(track.FilePath!)?.Data;

    /// <summary>A button by its name, or by the label it shows.</summary>
    private static Button ButtonNamed(Window window, string name) => window.GetVisualDescendants().OfType<Button>().First(b => b.Name == name || b.Content as string == name);

    private static void Click(Window window, string buttonName)
    {
        var button = ButtonNamed(window, buttonName);
        Assert.True(button.IsEffectivelyEnabled, $"{buttonName} is disabled");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UxSession.Settle();
    }

    /// <summary>Opens the Artwork tab and waits until the dialog has read the file's art.</summary>
    private static void OpenArtworkTab(Window window, bool expectArt)
    {
        window.GetVisualDescendants().OfType<TabControl>().First().SelectedItem = window.FindControl<TabItem>("ArtworkTab");
        UxSession.Settle();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (expectArt && !ButtonNamed(window, "ArtworkDeleteButton").IsEffectivelyEnabled)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "The dialog did not show the file's artwork");
            UxSession.Settle();
        }
    }

    [Fact]
    public async Task Delete_then_Cancel_leaves_the_artwork_in_the_file()
    {
        var track = Track("Downhill", TinyPng());

        await _session.WithWindowAsync(() => new MediaInfoDialog(track, [track]), window =>
        {
            OpenArtworkTab(window, expectArt: true);
            Click(window, "ArtworkDeleteButton");
            Click(window, "Cancel");
            return true;
        });

        Assert.Equal(TinyPng(), ArtIn(track));
    }

    [Fact]
    public async Task Delete_then_OK_removes_the_artwork_from_the_file()
    {
        var track = Track("Downhill", TinyPng());

        await _session.WithWindowAsync(() => new MediaInfoDialog(track, [track]), window =>
        {
            OpenArtworkTab(window, expectArt: true);
            Click(window, "ArtworkDeleteButton");
            Assert.Equal(TinyPng(), ArtIn(track));   // nothing is written before OK
            Click(window, "OK");
            return true;
        });

        Assert.Null(ArtIn(track));
    }

    // Add opens the system's file picker, which a test cannot drive. ChooseArtwork is what
    // Add calls with the picked file.

    [Fact]
    public async Task Add_then_Cancel_leaves_the_file_without_artwork()
    {
        var track = Track("Downhill");
        var image = Image("cover.jpg", TinyJpeg());

        await _session.WithWindowAsync(() => new MediaInfoDialog(track, [track]), window =>
        {
            OpenArtworkTab(window, expectArt: false);
            ((MediaInfoDialog)window).ChooseArtwork(image);
            UxSession.Settle();

            // The chosen image is shown, and Delete is offered for it.
            Assert.NotNull(window.FindControl<Image>("ArtworkImage")!.Source);
            Assert.True(ButtonNamed(window, "ArtworkDeleteButton").IsEffectivelyEnabled);

            Click(window, "Cancel");
            return true;
        });

        Assert.Null(ArtIn(track));
    }

    [Fact]
    public async Task Add_then_OK_stores_the_image_in_the_file()
    {
        var track = Track("Downhill", TinyPng());
        var image = Image("cover.jpg", TinyJpeg());

        await _session.WithWindowAsync(() => new MediaInfoDialog(track, [track]), window =>
        {
            OpenArtworkTab(window, expectArt: true);
            ((MediaInfoDialog)window).ChooseArtwork(image);
            UxSession.Settle();
            Assert.Equal(TinyPng(), ArtIn(track));   // nothing is written before OK
            Click(window, "OK");
            return true;
        });

        Assert.Equal(TinyJpeg(), ArtIn(track));
    }

    [Fact]
    public async Task Add_then_Next_stores_the_image_in_the_track_that_was_open()
    {
        var first = Track("Downhill");
        var second = Track("Guard Rail");
        var image = Image("cover.png", TinyPng());

        await _session.WithWindowAsync(() => new MediaInfoDialog(first, [first, second]), window =>
        {
            OpenArtworkTab(window, expectArt: false);
            ((MediaInfoDialog)window).ChooseArtwork(image);
            Click(window, "Next");
            Click(window, "Cancel");
            return true;
        });

        Assert.Equal(TinyPng(), ArtIn(first));
        Assert.Null(ArtIn(second));
    }

    [Fact]
    public async Task A_file_that_is_not_an_image_is_refused_when_it_is_chosen()
    {
        var track = Track("Downhill", TinyPng());
        var notAnImage = Image("cover.png", System.Text.Encoding.ASCII.GetBytes("this is text"));

        var status = await _session.WithWindowAsync(() => new MediaInfoDialog(track, [track]), window =>
        {
            OpenArtworkTab(window, expectArt: true);
            ((MediaInfoDialog)window).ChooseArtwork(notAnImage);
            UxSession.Settle();
            var text = window.FindControl<TextBlock>("ArtworkStatusText")!.Text;
            Click(window, "OK");
            return text;
        });

        Assert.Equal("That file isn't a JPEG or PNG image.", status);
        Assert.Equal(TinyPng(), ArtIn(track));
    }
}
