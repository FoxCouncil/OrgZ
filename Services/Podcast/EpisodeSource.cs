// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Services.Podcast;

/// <summary>
/// What the player is given for a podcast episode: the downloaded file, or the feed's audio
/// address.
///
/// The address is written by whoever publishes the feed. The decoder opens more than web
/// addresses: a <c>file:</c> or <c>smb:</c> address makes this computer sign in to a server of
/// the publisher's choosing, and a path plays a file from this computer. So an episode is
/// streamed only from an http or https address.
/// </summary>
internal static class EpisodeSource
{
    /// <summary>Where to play from, and whether that is a file on this computer.</summary>
    internal readonly record struct Choice(string Source, bool IsLocal);

    /// <summary>
    /// The downloaded file when it is there, otherwise the address when it is a web address,
    /// otherwise null: there is nothing safe to play.
    /// </summary>
    internal static Choice? Choose(string? localPath, string? enclosureUrl, Func<string, bool> fileExists)
    {
        if (localPath is not null)
        {
            return fileExists(localPath) ? new Choice(localPath, IsLocal: true) : null;
        }

        return IsStreamable(enclosureUrl) ? new Choice(enclosureUrl!.Trim(), IsLocal: false) : null;
    }

    /// <summary>True when <paramref name="enclosureUrl"/> is an address an episode may be streamed or downloaded from.</summary>
    internal static bool IsStreamable(string? enclosureUrl) => Helpers.WebLink.IsWeb(enclosureUrl);
}
