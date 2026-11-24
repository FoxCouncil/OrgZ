// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Interactivity;
using OrgZ.Models;
using OrgZ.ViewModels;

namespace OrgZ.Controls;

public partial class PodcastsSubscriptionsView : UserControl
{
    public PodcastsSubscriptionsView()
    {
        InitializeComponent();
    }

    private PodcastsViewModel? ViewModel => DataContext as PodcastsViewModel;

    private void SubscriptionTile_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => SubscriptionTile_ClickAsync(sender, e), nameof(SubscriptionTile_Click));

    private async Task SubscriptionTile_ClickAsync(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PodcastSubscription sub } && ViewModel is { } vm)
        {
            await vm.OpenSubscriptionAsync(sub);
        }
    }

    private void AddRss_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => AddRss_ClickAsync(sender, e), nameof(AddRss_Click));

    private async Task AddRss_ClickAsync(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || TopLevel.GetTopLevel(this) is not Window window)
        {
            return;
        }

        var urlBox = new TextBox { PlaceholderText = "RSS feed URL (https://...)", MinWidth = 360 };
        string? entered = null;
        var dialog = new Window
        {
            Title = "Add RSS Feed",
            MinWidth = 420,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Classes = { "orgzDialog" },
        };
        var add = new Button { Content = "Add", MinWidth = 80, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        add.Click += (_, _) => { entered = urlBox.Text; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(16),
            Spacing = 12,
            Children =
            {
                urlBox,
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { add, cancel },
                },
            },
        };

        await dialog.ShowDialog(window);

        if (!string.IsNullOrWhiteSpace(entered))
        {
            await vm.AddByRssUrlAsync(entered);
        }
    }

    private void ImportOpml_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => ImportOpml_ClickAsync(sender, e), nameof(ImportOpml_Click));

    private async Task ImportOpml_ClickAsync(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var files = await top.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "Import OPML",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new Avalonia.Platform.Storage.FilePickerFileType("OPML") { Patterns = ["*.opml", "*.xml"] },
            ],
        });

        if (files.Count == 0)
        {
            return;
        }

        await using var stream = await files[0].OpenReadAsync();
        using var reader = new StreamReader(stream);
        await vm.ImportOpmlAsync(await reader.ReadToEndAsync());
    }

    private void ExportOpml_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => ExportOpml_ClickAsync(sender, e), nameof(ExportOpml_Click));

    private async Task ExportOpml_ClickAsync(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var file = await top.StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = "Export OPML",
            SuggestedFileName = "orgz-podcasts.opml",
            DefaultExtension = "opml",
        });

        if (file is null)
        {
            return;
        }

        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(vm.ExportOpml());
    }
}
