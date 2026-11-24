// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace OrgZ.Views;

public partial class MessageLogDialog : Window
{
    private ObservableCollection<string> _messages = [];

    public MessageLogDialog()
    {
        InitializeComponent();
    }

    public MessageLogDialog(ObservableCollection<string> messages, string title = "Messages")
    {
        InitializeComponent();

        WindowSizeTracker.Track(this, "MessageLog");

        _messages = messages;
        Title = title;
        HeaderText.Text = title;

        MessageList.ItemsSource = _messages;
        UpdateCount();

        // The list belongs to the main window and outlives this one: stop listening on close,
        // or every log window ever opened stays in memory.
        _messages.CollectionChanged += OnMessagesChanged;
        Closed += (_, _) =>
        {
            _messages.CollectionChanged -= OnMessagesChanged;
            MessageList.ItemsSource = null;
        };

        if (title.Contains("Error", StringComparison.OrdinalIgnoreCase))
        {
            HeaderIcon.Value = "fa-solid fa-circle-exclamation";
            HeaderIcon.Foreground = Avalonia.Media.Brushes.OrangeRed;
        }
    }

    private void OnMessagesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => UpdateCount();

    private void UpdateCount()
    {
        CountText.Text = _messages.Count > 0 ? $"({_messages.Count})" : "";
    }

    /// <summary>Copies the selected messages - or all of them when nothing is selected.</summary>
    private void CopyButton_Click(object? sender, RoutedEventArgs e) => Helpers.TaskObserver.Run(() => CopyButton_ClickAsync(sender, e), nameof(CopyButton_Click));

    private async Task CopyButton_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var selected = MessageList.SelectedItems?.OfType<string>().ToList();
        var lines = selected is { Count: > 0 } ? selected : _messages.ToList();
        if (lines.Count == 0 || Clipboard is null)
        {
            return;
        }

        await Clipboard.SetTextAsync(string.Join(Environment.NewLine, lines));
    }

    private void ClearButton_Click(object? sender, RoutedEventArgs e)
    {
        _messages.Clear();
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}
