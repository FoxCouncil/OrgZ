// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace OrgZ.Services;

/// <summary>
/// The warnings and errors of this run, for the message log window. The logger writes each
/// event of Warning or higher here (<see cref="Logging.AddMessageLog"/>); the main window shows
/// how many there are and opens the list. The newest <see cref="Limit"/> lines are kept.
/// </summary>
internal sealed class MessageLogSink : ILogEventSink
{
    internal const int Limit = 500;

    public static MessageLogSink Instance { get; } = new();

    private static readonly MessageTemplateTextFormatter _message = new("{Message:lj}");

    private readonly object _gate = new();
    private readonly Queue<string> _recent = new();
    private Action<string>? _listeners;

    public void Emit(LogEvent logEvent)
    {
        var line = Format(logEvent);

        // The listeners are called under the gate so a listener that attaches now gets each
        // line once: from the list it is handed, or from this call. A listener must not block.
        lock (_gate)
        {
            _recent.Enqueue(line);
            while (_recent.Count > Limit)
            {
                _recent.Dequeue();
            }

            _listeners?.Invoke(line);
        }
    }

    /// <summary>
    /// Starts sending each new line to <paramref name="listener"/>, on the thread that logged
    /// it. Returns the lines so far, oldest first.
    /// </summary>
    internal List<string> Attach(Action<string> listener)
    {
        lock (_gate)
        {
            _listeners += listener;
            return [.. _recent];
        }
    }

    internal void Detach(Action<string> listener)
    {
        lock (_gate)
        {
            _listeners -= listener;
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _recent.Clear();
        }
    }

    /// <summary>One line: the time, the level, the class that logged it, the text, and the error behind it.</summary>
    internal static string Format(LogEvent logEvent)
    {
        using var text = new StringWriter();
        text.Write(logEvent.Timestamp.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        text.Write(logEvent.Level switch
        {
            LogEventLevel.Warning => "  Warning  ",
            LogEventLevel.Error => "  Error  ",
            LogEventLevel.Fatal => "  Fatal  ",
            _ => "  ",
        });

        if (logEvent.Properties.TryGetValue(Constants.SourceContextPropertyName, out var source) && source is ScalarValue { Value: string name })
        {
            text.Write(name[(name.LastIndexOf('.') + 1)..]);
            text.Write(": ");
        }

        _message.Format(logEvent, text);

        if (logEvent.Exception is { } error)
        {
            text.Write($" ({error.GetType().Name}: {error.Message})");
        }

        return text.ToString();
    }
}
