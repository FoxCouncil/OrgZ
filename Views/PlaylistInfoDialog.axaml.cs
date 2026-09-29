// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Interactivity;
using OrgZ.Services;

namespace OrgZ.Views;

/// <summary>
/// Get Info for a playlist. Folder and Year are editable - they are what the .m3u8 itself carries;
/// the rest is shown read-only. Returns the edited <see cref="PlaylistInfoEdit"/> on OK, null on Cancel.
/// </summary>
public partial class PlaylistInfoDialog : Window
{
    /// <summary>What the dialog shows. Everything but Folder and Year is display text.</summary>
    public sealed record Info(string Name, string Folder, int? Year, string Songs, string Time, string Size, string Source, string File, string Created, string Modified);

    public PlaylistInfoDialog() : this(new Info("", "", null, "", "", "", "", "", "", "")) { }

    public PlaylistInfoDialog(Info info)
    {
        InitializeComponent();

        NameBox.Text = info.Name;
        FolderBox.Text = info.Folder;
        YearBox.Text = info.Year is { } y ? y.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
        SongsBox.Text = info.Songs;
        TimeBox.Text = info.Time;
        SizeBox.Text = info.Size;
        SourceBox.Text = info.Source;
        FileBox.Text = info.File;
        CreatedBox.Text = info.Created;
        ModifiedBox.Text = info.Modified;

        // OK only while the year reads as one (or is empty, which clears it).
        YearBox.TextChanged += (_, _) => OkButton.IsEnabled = TryReadYear(YearBox.Text, out _);

        Loaded += (_, _) => YearBox.Focus();
    }

    /// <summary>Empty clears the year; otherwise it must read as one (a full date gives its first four digits).</summary>
    internal static bool TryReadYear(string? text, out int? year)
    {
        year = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }
        year = PlaylistExporter.ParseYear(text);
        return year is not null;
    }

    private void OkButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!TryReadYear(YearBox.Text, out var year))
        {
            return;
        }
        Close(new PlaylistInfoEdit(PlaylistFolderSync.NormalizeFolder(FolderBox.Text), year));
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}

/// <summary>The editable part of a playlist's Get Info: its folder and its year.</summary>
public sealed record PlaylistInfoEdit(string Folder, int? Year);
