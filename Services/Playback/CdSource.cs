// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using FoxRedbook;
using OrgZ.Services.AudioOutput;

namespace OrgZ.Services;

/// <summary>
/// One track of an audio CD, read from the drive sector by sector. A sector of an audio disc
/// is PCM already (16-bit stereo, 44,100 samples a second), so nothing decodes it: what the
/// drive gives goes to the output as it is.
///
/// The drive is opened for the length of the playback and closed with the reader, so a rip
/// or an eject can have the drive when playback stops.
/// </summary>
public sealed class CdSource : PlaybackSource
{
    /// <summary>How many sectors one read asks the drive for: a fifth of a second.</summary>
    private const int SectorsPerRead = 15;

    private readonly Func<IOpticalDrive> _openDrive;
    private readonly string _name;
    private readonly long _startLba;
    private readonly int _sectorCount;

    /// <param name="drivePath">The drive, as the disc library takes it: "D:" on Windows, "/dev/sr0" on Linux.</param>
    /// <param name="startLba">The first sector of the track.</param>
    /// <param name="sectorCount">The length of the track in sectors.</param>
    public CdSource(string drivePath, long startLba, int sectorCount)
        : this(() => OpticalDrive.Open(drivePath), drivePath, startLba, sectorCount)
    {
    }

    /// <summary>For a test: the same source on a stand-in drive.</summary>
    internal CdSource(Func<IOpticalDrive> openDrive, string name, long startLba, int sectorCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startLba);
        ArgumentOutOfRangeException.ThrowIfNegative(sectorCount);
        _openDrive = openDrive;
        _name = name;
        _startLba = startLba;
        _sectorCount = sectorCount;
    }

    public override string Describe() => $"CD {_name} sectors {_startLba}+{_sectorCount}";

    /// <summary>
    /// How far a disc is read ahead of the output, in milliseconds. A drive gives the sound
    /// at about the speed it plays, with a pause each time it moves to another place, so
    /// with nothing held the sound stalls between reads.
    /// </summary>
    public const int ReadAhead = 3000;

    public override int ReadAheadMs => ReadAhead;

    /// <summary>
    /// For a track that follows another one of a disc. Later than the read-ahead is deep: by
    /// then the drive has read the track that plays to its end, so it goes on from there to
    /// this one and does not move to and fro between the two.
    /// </summary>
    internal const int OpenAhead = ReadAhead * 2 / 3;

    public override int OpenAheadMs => OpenAhead;

    private const string Scheme = "cdtrack:";

    /// <summary>
    /// The address of a track, as a CD track in the list keeps it: the first sector, the
    /// number of sectors, and the drive. <see cref="FromAddress"/> reads it back.
    /// </summary>
    public static string Address(string drivePath, long startLba, int sectorCount)
        => $"{Scheme}{startLba.ToString(System.Globalization.CultureInfo.InvariantCulture)}+{sectorCount.ToString(System.Globalization.CultureInfo.InvariantCulture)}@{drivePath}";

    /// <summary>The track an address names, or null when the text is not such an address.</summary>
    public static CdSource? FromAddress(string? address)
        => TryParseAddress(address, out var drivePath, out var startLba, out var sectorCount) ? new CdSource(drivePath, startLba, sectorCount) : null;

    /// <summary>Reads an address made by <see cref="Address"/>. False for any other text.</summary>
    internal static bool TryParseAddress(string? address, out string drivePath, out long startLba, out int sectorCount)
    {
        drivePath = string.Empty;
        startLba = 0;
        sectorCount = 0;

        if (address is null || !address.StartsWith(Scheme, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = address[Scheme.Length..];
        var plus = rest.IndexOf('+');
        var at = rest.IndexOf('@');
        if (plus <= 0 || at <= plus + 1 || at == rest.Length - 1)
        {
            return false;
        }

        if (!long.TryParse(rest[..plus], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out startLba)
            || !int.TryParse(rest[(plus + 1)..at], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out sectorCount))
        {
            return false;
        }

        drivePath = rest[(at + 1)..];
        return true;
    }

    /// <summary>The sector a position in the track is in. A position past the end is the end.</summary>
    internal static long SectorAt(long positionMs, int sectorCount)
        => Math.Clamp(positionMs * CdConstants.SectorsPerSecond / 1000, 0, sectorCount);

    public override PcmReader Open(long startMs)
    {
        var skip = SectorAt(Math.Max(0, startMs), _sectorCount);
        return new Reader(_openDrive(), _startLba + skip, _sectorCount - (int)skip, _sectorCount * 1000L / CdConstants.SectorsPerSecond);
    }

    private sealed class Reader : PcmReader
    {
        private readonly IOpticalDrive _drive;
        private readonly CancellationTokenSource _stop = new();
        private readonly byte[] _sectors = new byte[SectorsPerRead * CdConstants.SectorSize];
        private readonly long _durationMs;
        private long _lba;
        private int _left;
        private int _buffered;
        private int _bufferAt;
        private string? _failure;
        private int _driveClosed;

        public Reader(IOpticalDrive drive, long lba, int sectors, long durationMs)
        {
            _drive = drive;
            _durationMs = durationMs;
            _lba = lba;
            _left = sectors;
        }

        public override AudioFormat Format => AudioFormat.CdDaStereo16;

        public override string? Failure => _failure;

        public override long? DurationMs => _durationMs;

        public override int Read(Span<byte> buffer)
        {
            if (_bufferAt >= _buffered)
            {
                if (_left <= 0 || _stop.IsCancellationRequested)
                {
                    return 0;
                }

                var count = Math.Min(SectorsPerRead, _left);
                try
                {
                    var read = _drive.ReadSectorsAsync(_lba, count, _sectors.AsMemory(0, count * CdConstants.SectorSize), ReadOptions.None, _stop.Token).GetAwaiter().GetResult();
                    if (read <= 0)
                    {
                        _failure = $"The drive gave no data at sector {_lba}.";
                        return 0;
                    }

                    _lba += read;
                    _left -= read;
                    _buffered = read * CdConstants.SectorSize;
                    _bufferAt = 0;

                    // The last sector is here: the track that follows may open the drive
                    // while this one still plays.
                    if (_left <= 0)
                    {
                        CloseDrive();
                    }
                }
                catch (OperationCanceledException)
                {
                    return 0;
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested)
                {
                    // A scratch, a disc taken out, a drive that went away.
                    _failure = ex.Message;
                    return 0;
                }
                catch (Exception)
                {
                    // Closed under the read: a stop or a seek.
                    return 0;
                }
            }

            var give = Math.Min(buffer.Length, _buffered - _bufferAt);
            _sectors.AsSpan(_bufferAt, give).CopyTo(buffer);
            _bufferAt += give;
            return give;
        }

        public override void Dispose()
        {
            _stop.Cancel();
            CloseDrive();

            // The token source is not disposed: a read on the pump thread can still hold its token.
        }

        private void CloseDrive()
        {
            if (Interlocked.Exchange(ref _driveClosed, 1) != 0)
            {
                return;
            }

            try
            {
                (_drive as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // The handle is gone either way.
            }
        }
    }
}
