// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Services.AudioOutput;

/// <summary>
/// Tells a device that plays audio from one that only pretends to.
///
/// A sound card takes at least as long to finish a buffer as the buffer lasts. A device that was
/// unplugged can keep "finishing" buffers the instant they are handed over. Nothing is heard, and
/// nothing holds the decoder to real time, so the track runs at many times speed. Error codes
/// do not cover this case, because the write itself reports success.
/// </summary>
internal static class DeviceLossRule
{
    /// <summary>How many buffers in a row must finish too fast before the device is called lost.</summary>
    internal const int ConsecutiveFastCompletions = 4;

    // A quarter of the buffer's own length. Far below anything a real device does, and far
    // above the microseconds a dead one takes.
    private const double MinimumFractionOfDuration = 0.25;

    /// <summary>
    /// True when a buffer of <paramref name="bufferBytes"/> was reported finished sooner after
    /// it was handed over than any real device could have played it.
    /// </summary>
    internal static bool CompletedTooFast(TimeSpan sinceSubmitted, int bufferBytes, int bytesPerSecond)
    {
        if (bufferBytes <= 0 || bytesPerSecond <= 0)
        {
            return false;
        }

        var duration = (double)bufferBytes / bytesPerSecond;
        return sinceSubmitted.TotalSeconds < duration * MinimumFractionOfDuration;
    }
}
