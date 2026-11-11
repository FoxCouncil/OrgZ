// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Serilog;

namespace OrgZ.Services.Podcast;

/// <summary>
/// How long a podcast episode is, for the device database. A device row with a length of zero
/// shows 0:00 and cannot be scrubbed, so "the tags would not read" must not end as zero while
/// another source knows the answer.
/// </summary>
internal static class EpisodeLength
{
    private static readonly ILogger _log = Logging.For("EpisodeLength");

    /// <summary>
    /// The downloaded file's own length when it has one; otherwise the length the feed states.
    /// Zero only when neither is known.
    /// </summary>
    public static int Milliseconds(int fromFileMs, int feedSeconds)
    {
        if (fromFileMs > 0)
        {
            return fromFileMs;
        }

        return feedSeconds > 0 ? (int)Math.Min(feedSeconds * 1000L, int.MaxValue) : 0;
    }

    /// <summary>
    /// <paramref name="knownMs"/> when it is known; otherwise the length read from
    /// <paramref name="audioFile"/> - the file as it lands on the device, which is readable
    /// after a transcode even when the download was not.
    /// </summary>
    public static int OrMeasured(int knownMs, string audioFile)
    {
        if (knownMs > 0)
        {
            return knownMs;
        }

        try
        {
            using var file = TagLib.File.Create(audioFile);
            return Math.Max(0, (int)file.Properties.Duration.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not read the length of {File}; the episode is written with no length", audioFile);
            return 0;
        }
    }
}
