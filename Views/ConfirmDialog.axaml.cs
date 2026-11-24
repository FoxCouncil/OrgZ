// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace OrgZ.Views;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog() : this("Confirm", "Are you sure?", "OK") { }

    public ConfirmDialog(string title, string message, string confirmLabel, bool showCancel = true)
    {
        InitializeComponent();

        Title = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmLabel;
        CancelButton.IsVisible = showCancel;

        // A notice has one button. Escape closes it too.
        ConfirmButton.IsCancel = !showCancel;
    }

    private void ConfirmButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(true);
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }
}
