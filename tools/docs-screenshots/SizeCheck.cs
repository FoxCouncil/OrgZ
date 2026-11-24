// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace OrgZ.DocsScreenshots;

/// <summary>
/// Opens each dialog at the size it has when the app opens it, drawn with the real fonts, and
/// reports what does not fit: text that is cut off, controls that end outside their window, and
/// areas that need a scroll bar. Run on each system with <c>--sizes &lt;folder&gt;</c>; the report is
/// <c>sizes.txt</c> and there is one picture per dialog and tab.
/// </summary>
internal static class SizeCheck
{
    public static int Run(string outDir, IReadOnlyList<(string Name, Func<Window> Build)> dialogs)
    {
        var report = new StringBuilder();
        var problems = 0;

        foreach (var (name, build) in dialogs)
        {
            var window = build();
            window.Show();
            window.FocusManager?.Focus(null);
            Settle();
            ApplyFloors(window);

            var tabs = window.GetVisualDescendants().OfType<TabControl>().FirstOrDefault();
            var pages = tabs is null
                ? [(Label: name, Index: -1)]
                : tabs.Items.OfType<TabItem>().Select((tab, index) => (Tab: tab, Index: index)).Where(t => t.Tab.IsVisible).Select(t => (Label: $"{name} / {t.Tab.Header}", t.Index)).ToList();

            foreach (var (label, index) in pages)
            {
                if (index >= 0)
                {
                    tabs!.SelectedIndex = index;
                    Settle();
                }

                var found = Problems(window);
                found.AddRange(ListChoices(window));
                found = found.Distinct().ToList();
                problems += found.Count(f => !f.StartsWith("scrolls", StringComparison.Ordinal));

                report.AppendLine($"{label}: {window.ClientSize.Width:0} x {window.ClientSize.Height:0}");
                foreach (var line in found)
                {
                    report.AppendLine("    " + line);
                }

                var file = string.Concat(label.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-'));
                window.CaptureRenderedFrame()?.Save(Path.Combine(outDir, "size-" + file + ".png"));
            }

            window.Close();
            Dispatcher.UIThread.RunJobs();
        }

        report.AppendLine(problems == 0 ? "No problem found." : $"{problems} problem(s).");
        File.WriteAllText(Path.Combine(outDir, "sizes.txt"), report.ToString());
        Console.Write(report.ToString());
        return problems == 0 ? 0 : 1;
    }

    /// <summary>
    /// A real window is never smaller than its MinWidth and MinHeight. The headless window does
    /// not hold to them, so a dialog that sizes to its content is widened and heightened here.
    /// </summary>
    private static void ApplyFloors(Window window)
    {
        if (window.ClientSize.Width < window.MinWidth)
        {
            window.SizeToContent = window.SizeToContent == SizeToContent.WidthAndHeight ? SizeToContent.Height : SizeToContent.Manual;
            window.Width = window.MinWidth;
            Settle();
        }

        if (window.ClientSize.Height < window.MinHeight)
        {
            window.SizeToContent = SizeToContent.Manual;
            window.Height = window.MinHeight;
            Settle();
        }
    }

    /// <summary>Chooses each entry of each list in turn and reports the ones the closed list cuts off.</summary>
    private static List<string> ListChoices(Window window)
    {
        var found = new List<string>();

        foreach (var list in window.GetVisualDescendants().OfType<ComboBox>().Where(c => c.IsEffectivelyVisible && c.IsEffectivelyEnabled && c.ItemCount > 1).ToList())
        {
            var chosen = list.SelectedIndex;
            for (var index = 0; index < list.ItemCount; index++)
            {
                if (index == chosen)
                {
                    continue;
                }

                list.SelectedIndex = index;
                Settle(3);
                found.AddRange(list.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && t.TextTrimming == Avalonia.Media.TextTrimming.None && t.TextLayout.TextLines.Any(line => line.HasOverflowed))
                    .Select(t => $"cut off: list choice \"{Shorten(t.Text!)}\" is wider than its {t.Bounds.Width:0} px"));
            }

            list.SelectedIndex = chosen;
            Settle(3);
        }

        return found;
    }

    private static void Settle(int passes = 12)
    {
        for (var pass = 0; pass < passes; pass++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(40);
        }
    }

    private static List<string> Problems(Window window)
    {
        var found = new List<string>();
        var client = new Rect(window.ClientSize);

        foreach (var visual in window.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible))
        {
            // What is inside a scrolling area may be larger than the window on purpose.
            var scrolled = visual.GetVisualAncestors().OfType<ScrollContentPresenter>().Any();

            if (visual is ScrollViewer scroller && (scroller.Extent.Height > scroller.Viewport.Height + 0.5 || scroller.Extent.Width > scroller.Viewport.Width + 0.5))
            {
                found.Add($"scrolls: {Describe(scroller)} needs {scroller.Extent.Width:0} x {scroller.Extent.Height:0}, shows {scroller.Viewport.Width:0} x {scroller.Viewport.Height:0}");
            }

            if (visual is TextBlock text && !string.IsNullOrEmpty(text.Text))
            {
                // A line that ends in "…" on purpose is not a fault.
                var trimmed = text.TextTrimming != Avalonia.Media.TextTrimming.None;
                if (!trimmed && text.TextLayout.TextLines.Any(line => line.HasOverflowed))
                {
                    found.Add($"cut off: \"{Shorten(text.Text)}\" is wider than its {text.Bounds.Width:0} px");
                }

                if (!trimmed && text.TextLayout.Height > text.Bounds.Height + 0.5)
                {
                    found.Add($"cut off: \"{Shorten(text.Text)}\" is {text.TextLayout.Height:0} px high in {text.Bounds.Height:0} px");
                }
            }

            if (!scrolled && visual is TextBlock or Button or CheckBox or RadioButton or ComboBox or TextBox or Slider)
            {
                var origin = visual.TranslatePoint(default, window);
                if (!scrolled && origin is { } at)
                {
                    var bounds = new Rect(at, visual.Bounds.Size);
                    if (bounds.Right > client.Right + 0.5 || bounds.Bottom > client.Bottom + 0.5 || bounds.X < -0.5 || bounds.Y < -0.5)
                    {
                        found.Add($"outside: {Describe(visual)} ends at {bounds.Right:0}, {bounds.Bottom:0}; the window is {client.Width:0} x {client.Height:0}");
                    }
                }
            }
        }

        return found.Distinct().ToList();
    }

    private static string Describe(Control control) => control switch
    {
        { Name: { Length: > 0 } name } => $"{control.GetType().Name} {name}",
        TextBlock { Text: { } text } => $"TextBlock \"{Shorten(text)}\"",
        ContentControl { Content: string content } => $"{control.GetType().Name} \"{Shorten(content)}\"",
        _ => control.GetType().Name,
    };

    private static string Shorten(string text)
    {
        text = text.ReplaceLineEndings(" ");
        return text.Length <= 40 ? text : text[..40] + "…";
    }
}
