// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using OrgZ.Controls;

namespace OrgZ.Tests.Ux;

/// <summary>
/// Writes down what a window shows a person, as text: its title, its menus, every label,
/// button, tick box, list of choices, tab and grid column, in the order they are laid out.
///
/// The text names nothing from the code. No field, command or view-model member is in it, only
/// what is on the screen. So a change that moves code around leaves it byte-for-byte the same,
/// and a change to what a person sees changes it. That is the whole use of it: the difference
/// between two of these is the visible change, and nothing else.
/// </summary>
internal static class UiSurface
{
    /// <summary>The surface of <paramref name="window"/>. <paramref name="tidy"/> replaces text that differs per run (a temp folder, the version).</summary>
    public static string Describe(Window window, Func<string, string>? tidy = null)
    {
        var sb = new StringBuilder();
        sb.Append("Window ").Append(Quote(window.Title)).Append('\n');

        if (NativeMenu.GetMenu(window) is { } menu)
        {
            sb.Append("  Menu bar\n");
            WriteNativeMenu(sb, menu, 2);
        }

        foreach (var child in window.GetLogicalChildren())
        {
            Visit(sb, child, 1);
        }

        var text = sb.ToString();
        return tidy is null ? text : tidy(text);
    }

    /// <summary>The surface of one part of a window: a menu that a gesture opened, a panel, a single control.</summary>
    public static string DescribePart(ILogical part, Func<string, string>? tidy = null)
    {
        var sb = new StringBuilder();

        if (part is ContextMenu or MenuFlyoutPresenter)
        {
            foreach (var entry in part.GetLogicalChildren())
            {
                Visit(sb, entry, 0);
            }
        }
        else
        {
            Visit(sb, part, 0);
        }

        var text = sb.ToString();
        return tidy is null ? text : tidy(text);
    }

    private static void WriteNativeMenu(StringBuilder sb, NativeMenu menu, int depth)
    {
        foreach (var entry in menu.Items)
        {
            if (entry is NativeMenuItemSeparator)
            {
                Line(sb, depth, "---");
                continue;
            }

            if (entry is not NativeMenuItem item)
            {
                continue;
            }

            var line = new StringBuilder(item.Header ?? "(no text)");
            if (item.Gesture is { } gesture)
            {
                line.Append("  [").Append(gesture).Append(']');
            }

            if (item.IsChecked)
            {
                line.Append("  (ticked)");
            }

            if (!item.IsEnabled)
            {
                line.Append("  (disabled)");
            }

            Line(sb, depth, line.ToString());

            if (item.Menu is { } sub)
            {
                WriteNativeMenu(sb, sub, depth + 1);
            }
        }
    }

    private static void Visit(StringBuilder sb, ILogical node, int depth)
    {
        if (node is Visual { IsVisible: false })
        {
            return;
        }

        var childDepth = depth;
        var descend = true;

        switch (node)
        {
            case TabControl tabs:
            {
                // Each tab once, with what is on it. The control also holds the open tab's
                // content a second time, to draw it; that copy is not a second thing on screen.
                foreach (var tab in tabs.GetLogicalChildren().OfType<TabItem>())
                {
                    Visit(sb, tab, depth);
                }

                descend = false;
            }
            break;

            case TabItem tab:
            {
                Line(sb, depth, $"Tab {Quote(TextOf(tab.Header))}{(tab.IsSelected ? "  (open)" : "")}");
                childDepth = depth + 1;
            }
            break;

            case MenuItem item:
            {
                var line = new StringBuilder("Item ").Append(Quote(TextOf(item.Header)));
                if (item.InputGesture is { } gesture)
                {
                    line.Append("  [").Append(gesture).Append(']');
                }

                Flags(line, item);
                Line(sb, depth, line.ToString());

                // Only what is in its submenu. Once a menu has been opened its own label also
                // exists as a child, and that is the same text a second time.
                foreach (var entry in item.GetLogicalChildren().Where(c => c is MenuItem or Separator))
                {
                    Visit(sb, entry, depth + 1);
                }

                descend = false;
            }
            break;

            case Separator:
            {
                Line(sb, depth, "---");
                descend = false;
            }
            break;

            case CheckBox check:
            {
                var line = new StringBuilder("Tick box ").Append(Quote(TextOf(check.Content))).Append(check.IsChecked == true ? "  (ticked)" : "");
                Flags(line, check);
                Line(sb, depth, line.ToString());
                descend = false;
            }
            break;

            case RadioButton radio:
            {
                var line = new StringBuilder("Choice ").Append(Quote(TextOf(radio.Content))).Append(radio.IsChecked == true ? "  (chosen)" : "");
                Flags(line, radio);
                Line(sb, depth, line.ToString());
                descend = false;
            }
            break;

            case Button button:
            {
                var line = new StringBuilder("Button ").Append(Quote(ButtonText(button)));
                if (ToolTip.GetTip(button) is { } tip && TextOf(tip) is { Length: > 0 } tipText)
                {
                    line.Append("  tip=").Append(Quote(tipText));
                }

                if (button is ToggleButton { IsChecked: true })
                {
                    line.Append("  (on)");
                }

                if (button.IsDefault)
                {
                    line.Append("  (Enter)");
                }

                if (button.IsCancel)
                {
                    line.Append("  (Escape)");
                }

                Flags(line, button);
                Line(sb, depth, line.ToString());
                descend = false;
            }
            break;

            case ComboBox combo:
            {
                var choices = combo.Items.Select(i => TextOf(i is ContentControl c ? c.Content : i));
                var line = new StringBuilder("List ").Append(Quote(TextOf(combo.SelectedItem is ContentControl s ? s.Content : combo.SelectedItem)))
                    .Append(" of [").Append(string.Join(", ", choices)).Append(']');
                Flags(line, combo);
                Line(sb, depth, line.ToString());
                descend = false;
            }
            break;

            case TextBox box:
            {
                var line = new StringBuilder("Input ").Append(Quote(box.PasswordChar == default ? box.Text : new string('*', box.Text?.Length ?? 0)));
                if (!string.IsNullOrEmpty(box.Watermark))
                {
                    line.Append("  hint=").Append(Quote(box.Watermark));
                }

                Flags(line, box);
                Line(sb, depth, line.ToString());
                descend = false;
            }
            break;

            case NumericUpDown number:
            {
                var line = new StringBuilder("Number ").Append(number.Value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(empty)");
                Flags(line, number);
                Line(sb, depth, line.ToString());
                descend = false;
            }
            break;

            case DataGrid grid:
            {
                WriteGrid(sb, grid, depth);
                descend = false;
            }
            break;

            case Slider slider:
            {
                var line = new StringBuilder("Slider");
                Flags(line, slider);
                Line(sb, depth, line.ToString());
                descend = false;
            }
            break;

            case ProgressBar:
            {
                Line(sb, depth, "Progress bar");
                descend = false;
            }
            break;

            case RatingStars stars:
            {
                Line(sb, depth, $"Stars {Quote(TextOf(stars))}{(stars.IsEditable ? "  (click to set)" : "")}");
                descend = false;
            }
            break;

            case TextBlock block:
            {
                if (TextOf(block) is { Length: > 0 } text)
                {
                    Line(sb, depth, $"Text {Quote(text)}");
                }

                descend = false;
            }
            break;

            case HeaderedContentControl group when TextOf(group.Header) is { Length: > 0 } header:
            {
                Line(sb, depth, $"Group {Quote(header)}");
                childDepth = depth + 1;
            }
            break;

            case UserControl part when part.GetType().Namespace == "OrgZ.Controls":
            {
                Line(sb, depth, $"[{part.GetType().Name}]");
                childDepth = depth + 1;
            }
            break;
        }

        if (node is Control { ContextMenu: { } context })
        {
            Line(sb, childDepth, "Right-click menu");
            foreach (var entry in context.GetLogicalChildren())
            {
                Visit(sb, entry, childDepth + 1);
            }
        }

        if (!descend)
        {
            return;
        }

        foreach (var child in node.GetLogicalChildren())
        {
            Visit(sb, child, childDepth);
        }
    }

    private static void WriteGrid(StringBuilder sb, DataGrid grid, int depth)
    {
        var columns = grid.Columns.Where(c => c.IsVisible).OrderBy(c => c.DisplayIndex).ToList();
        var headers = columns.Select(c => TextOf(c.Header) is { Length: > 0 } h ? h : "(blank)");
        Line(sb, depth, $"Grid [{string.Join(" | ", headers)}]");

        // Rows as drawn: only the ones on screen exist, and five is enough to show how each
        // column writes its values.
        var rows = grid.GetVisualDescendants().OfType<DataGridRow>().Where(r => r.IsVisible).OrderBy(r => r.Index).Take(5);
        foreach (var row in rows)
        {
            // Left to right as drawn. A hidden column still has a cell; it is not on screen.
            var cells = row.GetVisualDescendants().OfType<DataGridCell>()
                .Where(cell => cell.IsVisible && cell.Bounds.Width > 0)
                .OrderBy(cell => cell.Bounds.X)
                .Select(CellText);
            Line(sb, depth + 1, $"Row {string.Join(" | ", cells.Select(c => c.Length == 0 ? "-" : c))}");
        }
    }

    /// <summary>What one cell shows: its text, and its stars when it draws a rating.</summary>
    private static string CellText(DataGridCell cell)
    {
        var parts = new List<string>();

        foreach (var visual in cell.GetVisualDescendants())
        {
            if (visual is TextBlock { IsVisible: true } block && TextOf(block) is { Length: > 0 } text)
            {
                parts.Add(text);
            }
            else if (visual is RatingStars { Rating: > 0 } stars)
            {
                parts.Add(TextOf(stars));
            }
            else if (visual is AvaloniaObject picture && visual.IsVisible && IconOf(picture) is { Length: > 0 } icon)
            {
                parts.Add($"<{icon}>");
            }
        }

        return string.Join(" ", parts);
    }

    private static void Flags(StringBuilder line, Control control)
    {
        if (!control.IsEnabled)
        {
            line.Append("  (disabled)");
        }
    }

    /// <summary>What a button says: its text, else the text inside it, else the name of its picture.</summary>
    private static string ButtonText(Button button)
    {
        if (TextOf(button.Content) is { Length: > 0 } direct)
        {
            return direct;
        }

        if (IconOf(button) is { Length: > 0 } icon)
        {
            return $"<{icon}>";
        }

        if (button.Content is ILogical content)
        {
            var parts = content.GetSelfAndLogicalDescendants()
                .Select(part => part is TextBlock t ? TextOf(t) : part is AvaloniaObject o && IconOf(o) is { Length: > 0 } i ? $"<{i}>" : string.Empty)
                .Where(p => p.Length > 0);
            return string.Join(" ", parts);
        }

        return string.Empty;
    }

    /// <summary>The picture a control carries, by its icon name. Read by property name, so the icon library is not a dependency of the suite.</summary>
    private static string? IconOf(AvaloniaObject control)
    {
        if (control.GetType().Name == "Icon" && control.GetType().GetProperty("Value")?.GetValue(control) is string value)
        {
            return value;
        }

        var attached = AvaloniaPropertyRegistry.Instance.GetRegisteredAttached(control.GetType())
            .FirstOrDefault(p => p.Name == "Icon" && p.OwnerType.Name == "Attached");

        return attached is not null && control.IsSet(attached) ? control.GetValue(attached) as string : null;
    }

    /// <summary>What a piece of content says: its text, or its stars in words when it draws a rating.</summary>
    internal static string TextOf(object? content)
    {
        switch (content)
        {
            case null:
            {
                return string.Empty;
            }

            case RatingStars stars:
            {
                return $"{stars.Rating ?? 0} of 5 stars";
            }

            case string text:
            {
                return OneLine(text);
            }

            case TextBlock block:
            {
                if (!string.IsNullOrEmpty(block.Text))
                {
                    return OneLine(block.Text);
                }

                return block.Inlines is { Count: > 0 } inlines
                    ? OneLine(string.Concat(inlines.Select(i => i is Run run ? run.Text : i is LineBreak ? " " : string.Empty)))
                    : string.Empty;
            }

            case ILogical logical:
            {
                return string.Join(" ", logical.GetSelfAndLogicalDescendants().OfType<TextBlock>().Select(TextOf).Where(t => t.Length > 0));
            }

            default:
            {
                return OneLine(content.ToString() ?? string.Empty);
            }
        }
    }

    private static string OneLine(string text)
        => string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Quote(string? text) => "\"" + (text ?? string.Empty) + "\"";

    private static void Line(StringBuilder sb, int depth, string text)
        => sb.Append(' ', depth * 2).Append(text).Append('\n');
}
