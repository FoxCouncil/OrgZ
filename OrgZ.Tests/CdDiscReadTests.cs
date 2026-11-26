// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using FoxRedbook;
using TrackInfo = FoxRedbook.TrackInfo;

namespace OrgZ.Tests;

/// <summary>
/// What OrgZ makes of the disc in a drive: an audio CD is identified, a data disc is "not an
/// audio CD" and no fault. The drive is a stand-in that answers with a table of contents;
/// the disc library that reads it and computes the disc's identity is the real one.
/// </summary>
public class CdDiscReadTests
{
    /// <summary>A drive that holds a disc with the given tracks, and counts what it is asked.</summary>
    private sealed class DriveWithDisc(params TrackInfo[] tracks) : IOpticalDrive
    {
        public int TocReads { get; private set; }
        public int CdTextReads { get; private set; }

        public DriveInquiry Inquiry => default;

        public Task<TableOfContents> ReadTocAsync(CancellationToken cancellationToken = default)
        {
            TocReads++;
            return Task.FromResult(new TableOfContents
            {
                FirstTrackNumber = tracks[0].Number,
                LastTrackNumber = tracks[^1].Number,
                LeadOutLba = tracks[^1].StartLba + tracks[^1].SectorCount,
                Tracks = tracks.AsReadOnly(),
            });
        }

        public Task<int> ReadSectorsAsync(long lba, int count, Memory<byte> buffer, ReadOptions flags = default, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No test reads the sound of the disc.");

        public Task<CdText?> ReadCdTextAsync(CancellationToken cancellationToken = default)
        {
            CdTextReads++;
            return Task.FromResult<CdText?>(null);
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static TrackInfo Track(int number, long start, int sectors, TrackType type) => new() { Number = number, StartLba = start, SectorCount = sectors, Type = type, Control = (TrackControl)(type == TrackType.Data ? 4 : 0) };   // bit 2 of the control field marks a data track

    [Fact]
    public void An_audio_CD_is_identified()
    {
        using var drive = new DriveWithDisc(Track(1, 0, 15000, TrackType.Audio), Track(2, 15000, 20000, TrackType.Audio), Track(3, 35000, 18000, TrackType.Audio));

        var disc = CdAudioService.ReadAudioDisc(drive);

        Assert.NotNull(disc);
        Assert.Equal(3, disc.Toc.Tracks.Count);
        Assert.Equal(28, disc.MusicBrainzDiscId.Length);   // a MusicBrainz disc id is always 28 characters
    }

    [Fact]
    public void A_data_disc_is_not_an_audio_CD_and_reading_it_is_no_fault()
    {
        // A software CD or a DVD: one data track.
        using var drive = new DriveWithDisc(Track(1, 0, 300000, TrackType.Data));

        var disc = CdAudioService.ReadAudioDisc(drive);

        Assert.Null(disc);
        Assert.Equal(1, drive.TocReads);
        Assert.Equal(0, drive.CdTextReads);   // nothing more is asked of a disc that is not an audio CD
    }

    [Fact]
    public void A_disc_with_a_data_track_and_audio_tracks_is_an_audio_CD()
    {
        // An "enhanced" CD: the music, then a data session.
        using var drive = new DriveWithDisc(Track(1, 0, 15000, TrackType.Audio), Track(2, 15000, 20000, TrackType.Audio), Track(3, 46400, 30000, TrackType.Data));

        var disc = CdAudioService.ReadAudioDisc(drive);

        Assert.NotNull(disc);
        Assert.Equal(2, disc.Toc.Tracks.Count(t => t.Type == TrackType.Audio));
    }

    [Fact]
    public void The_disc_library_itself_refuses_a_data_disc_which_is_why_the_tracks_are_looked_at_first()
    {
        using var drive = new DriveWithDisc(Track(1, 0, 300000, TrackType.Data));

        // The call OrgZ made before: it throws, and OrgZ logged a warning with a stack each time the drive was looked at.
        var refused = Assert.ThrowsAny<Exception>(() => drive.ReadDiscInfoAsync().GetAwaiter().GetResult());

        Assert.Contains("no audio tracks", refused.Message);
    }
}
