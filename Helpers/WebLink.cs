// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using Serilog;

namespace OrgZ.Helpers;

/// <summary>
/// The one place OrgZ hands a link to the operating system.
///
/// A link can come from anywhere: a podcast feed's show notes, a radio directory, a library
/// shared by another computer. The operating system does not only open web pages when asked to
/// "open" a string. It runs whatever is registered for the scheme, and a bare path is a file to
/// start. So only <c>http</c> and <c>https</c> addresses with a host are opened. Everything
/// else is not a link.
/// </summary>
internal static class WebLink
{
    private static readonly ILogger _log = Logging.For("WebLink");

    /// <summary>True when <paramref name="url"/> is an absolute http or https address with a host.</summary>
    internal static bool TryParse(string? url, out Uri address)
    {
        address = null!;

        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(parsed.Host))
        {
            return false;
        }

        address = parsed;
        return true;
    }

    /// <summary>True when <paramref name="url"/> is a link OrgZ opens.</summary>
    internal static bool IsWeb(string? url) => TryParse(url, out _);

    /// <summary>Opens <paramref name="url"/> in the default browser. False when it is not a web address or the system refused.</summary>
    public static bool Open(string? url) => Open(url, Launch);

    /// <summary><see cref="Open(string?)"/> with the hand-off to the system passed in.</summary>
    internal static bool Open(string? url, Action<string> launch)
    {
        if (!TryParse(url, out var address))
        {
            if (!string.IsNullOrWhiteSpace(url))
            {
                _log.Warning("Not opening {Url}: not an http or https address", url);
            }

            return false;
        }

        try
        {
            // The parsed form, not the text as given: it is escaped, so nothing in it can be
            // read by a shell as a second argument or an option.
            launch(address.AbsoluteUri);
            return true;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "The system could not open {Url}", address.AbsoluteUri);
            return false;
        }
    }

    private static void Launch(string address)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = address,
            UseShellExecute = true,
        });
    }
}
