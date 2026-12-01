// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using OrgZ.Services.AudioOutput;

namespace OrgZ.Services;

/// <summary>
/// Sound decoded by an ffmpeg process: a file, a web address, or a live stream of bytes that
/// OrgZ hands to the decoder's standard input (radio).
///
/// ffmpeg writes a WAV stream of 32-bit samples to its standard output, at the sound's own
/// sample rate. The header of that stream says the rate and the channel count, so nothing has
/// to be known or guessed before the sound is opened. Sound with one channel is put on both
/// sides as it is; sound with more than two is mixed down to two. A lossless file comes out
/// sample for sample (a 16-bit sample in the top 16 bits, a 24-bit one in the top 24).
/// </summary>
public sealed partial class FfmpegSource : PlaybackSource
{
    /// <summary>
    /// What OrgZ says it is to a web server. A plain browser: some podcast hosts turn away or
    /// redirect anything else.
    /// </summary>
    internal const string WebUserAgent = Web.BrowserUa;

    private readonly string? _input;
    private readonly AudioPipe? _pipe;
    private readonly bool _isWeb;
    private readonly int _readAheadMs;

    private FfmpegSource(string? input, AudioPipe? pipe, bool isWeb, int readAheadMs)
    {
        _input = input;
        _pipe = pipe;
        _isWeb = isWeb;
        _readAheadMs = Math.Max(0, readAheadMs);
    }

    /// <summary>A file on this computer. <paramref name="readAheadMs"/> is for a file on a slow device (a disc); 0 for a disk.</summary>
    public static FfmpegSource ForFile(string path, int readAheadMs = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new FfmpegSource(path, null, isWeb: false, readAheadMs);
    }

    /// <summary>A file at an http or https address. ffmpeg makes the connection, and goes to a position with a byte-range request.</summary>
    public static FfmpegSource ForAddress(string url, int readAheadMs)
    {
        ArgumentException.ThrowIfNullOrEmpty(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Only an http or https address can be played.", nameof(url));
        }
        return new FfmpegSource(url, null, isWeb: true, readAheadMs);
    }

    /// <summary>A live stream: the bytes of <paramref name="pipe"/> go to the decoder as they come. It has no positions.</summary>
    public static FfmpegSource ForLive(AudioPipe pipe, int readAheadMs)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        return new FfmpegSource(null, pipe, isWeb: false, readAheadMs);
    }

    /// <summary>
    /// The ffmpeg program playback runs: the copy that ships with OrgZ when there is one,
    /// because that is the build playback was measured with; else one on the path.
    /// </summary>
    internal static string? Executable => ExecutableResolver.FindBundledFirst("ffmpeg");

    /// <summary>True when an ffmpeg program is there to run.</summary>
    public static bool IsAvailable => Executable != null;

    public override bool CanSeek => _pipe is null;

    public override int ReadAheadMs => _readAheadMs;

    /// <summary>A file that asks for read-ahead is on a disc (macOS plays a CD's tracks that way): opened as late as <see cref="CdSource"/> is, for the same reason.</summary>
    public override int OpenAheadMs => !_isWeb && _readAheadMs > 0 ? Math.Min(_readAheadMs * 2 / 3, base.OpenAheadMs) : base.OpenAheadMs;

    /// <summary>
    /// A live stream waits for its whole read-ahead: what it holds at the start is all it
    /// will ever hold, because the rest comes no faster than it plays. A station that sends
    /// a burst at the connect has it at once.
    /// </summary>
    public override int PrerollMs => _pipe is not null ? _readAheadMs : base.PrerollMs;

    public override string Describe()
    {
        if (_pipe is not null)
        {
            return "live stream";
        }

        // The log gets the host of an address, not its path: a path can hold a token.
        return _isWeb && Uri.TryCreate(_input, UriKind.Absolute, out var uri) ? $"{uri.Scheme}://{uri.Host}/…" : Path.GetFileName(_input!);
    }

    internal static IReadOnlyList<string> Arguments(string? input, bool isWeb, long startMs)
    {
        // "level+info": each line of the report starts with its level, so the lines that
        // say why a decode failed can be told from the lines that describe the sound.
        var arguments = new List<string> { "-hide_banner", "-nostats", "-nostdin", "-loglevel", "level+info" };

        if (isWeb)
        {
            // A dropped connection is made again at the place it broke: without these, the
            // decoder takes a connection that was reset for the end of the file, and the
            // track is cut short with no error. NOT "-reconnect_streamed": for a server with
            // no byte ranges that one asks for the file again from its first byte and goes
            // on as if it had the rest, so the listener hears the start a second time; there
            // the sound ends at the break, which is the lesser fault. A server that says
            // nothing for 20 seconds ends the decode in place of a wait with no end.
            arguments.AddRange(["-user_agent", WebUserAgent, "-reconnect", "1", "-reconnect_on_network_error", "1", "-reconnect_delay_max", "5", "-rw_timeout", "20000000"]);

            // A server whose certificate is not good is refused. Newer builds do that by
            // themselves; the 7.1 build that ships for macOS takes any certificate unless
            // told. Only for an https address: the decoder stops with an error at an option
            // that nothing used, and a plain http connection uses no TLS. An address that
            // starts as http has no protection to keep: whoever could forge the certificate
            // at the end of its redirects could as well change the redirects.
            if (input is not null && input.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
            {
                arguments.AddRange(["-tls_verify", "1"]);
            }
        }

        if (startMs > 0)
        {
            // Before the input: ffmpeg goes to the place in the sound and decodes from
            // there, and drops the samples before the exact position.
            arguments.AddRange(["-ss", (startMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)]);
        }

        arguments.AddRange(["-i", input ?? "pipe:0"]);

        // The first audio stream only: no cover picture, no subtitles, no data. One channel
        // stays one and two stay two; any other layout is mixed to two.
        arguments.AddRange(["-vn", "-sn", "-dn", "-map", "0:a:0", "-af", "aformat=channel_layouts=mono|stereo", "-c:a", "pcm_s32le", "-bitexact", "-f", "wav", "pipe:1"]);
        return arguments;
    }

    public override PcmReader Open(long startMs)
    {
        var ffmpeg = Executable ?? throw new InvalidOperationException("The ffmpeg decoder was not found: not in the app's tools folder and not on the path.");

        var info = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = _pipe is not null,
            CreateNoWindow = true,
        };

        foreach (var argument in Arguments(_input, _isWeb, _pipe is null ? startMs : 0))
        {
            info.ArgumentList.Add(argument);
        }

        if (_isWeb && OperatingSystem.IsLinux() && LinuxCertificateFile(Environment.GetEnvironmentVariable, File.Exists) is { } certificates)
        {
            info.Environment["SSL_CERT_FILE"] = certificates;
        }

        var process = Process.Start(info) ?? throw new InvalidOperationException("The ffmpeg decoder did not start.");
        return new Reader(process, _pipe);
    }

    /// <summary>
    /// The file with the certificate authorities this Linux system trusts, for the decoder.
    /// Its own TLS library looks in /etc/ssl only, and not every distribution keeps them
    /// there: it would refuse every https address. Null when the person has set where to
    /// look, or when no known file is there; the decoder then looks where it always does.
    /// </summary>
    internal static string? LinuxCertificateFile(Func<string, string?> variable, Func<string, bool> exists)
    {
        if (!string.IsNullOrEmpty(variable("SSL_CERT_FILE")) || !string.IsNullOrEmpty(variable("SSL_CERT_DIR")))
        {
            return null;
        }

        string[] known =
        [
            "/etc/ssl/certs/ca-certificates.crt",                  // Debian, Ubuntu, Arch, Gentoo
            "/etc/pki/ca-trust/extracted/pem/tls-ca-bundle.pem",   // Fedora, RHEL
            "/etc/pki/tls/certs/ca-bundle.crt",                    // older Fedora, RHEL
            "/etc/ssl/ca-bundle.pem",                              // openSUSE
            "/etc/ssl/cert.pem",                                   // Alpine
        ];
        return known.FirstOrDefault(exists);
    }

    [GeneratedRegex(@"Duration: (\d+):(\d\d):(\d\d)\.(\d+)")]
    private static partial Regex DurationLine();

    /// <summary>The length a line of ffmpeg's report gives ("Duration: 00:03:45.12"), in milliseconds; null for any other line.</summary>
    internal static long? ParseDuration(string line)
    {
        var match = DurationLine().Match(line);
        if (!match.Success)
        {
            return null;
        }

        var hours = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minutes = long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var seconds = long.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        var fraction = double.Parse("0." + match.Groups[4].Value, CultureInfo.InvariantCulture);
        return (((hours * 60) + minutes) * 60 + seconds) * 1000 + (long)Math.Round(fraction * 1000);
    }

    /// <summary>The text of a report line that says something went wrong, without its level mark; null for any other line.</summary>
    internal static string? ParseProblem(string line)
    {
        foreach (var mark in (ReadOnlySpan<string>)["[error] ", "[fatal] ", "[panic] "])
        {
            var at = line.IndexOf(mark, StringComparison.Ordinal);
            if (at >= 0)
            {
                var text = line[(at + mark.Length)..].Trim();
                return text.Length > 0 ? text : null;
            }
        }
        return null;
    }

    internal sealed class Reader : PcmReader
    {
        private readonly Process _process;
        private readonly WavStreamReader _sound;
        private readonly object _reportGate = new();
        private readonly List<string> _problems = [];
        private readonly Thread? _feeder;
        private volatile bool _disposed;

        private bool _ended;

        private long _durationMs = -1;
        private volatile bool _durationIsEstimate;
        private string? _failure;

        public Reader(Process process, AudioPipe? pipe)
        {
            _process = process;
            DecoderId = process.Id;
            _sound = new WavStreamReader(process.StandardOutput.BaseStream);

            // The report is read as it comes: a decoder with a full report pipe stops.
            process.ErrorDataReceived += (_, e) => OnReportLine(e.Data);
            process.BeginErrorReadLine();

            if (pipe is not null)
            {
                var input = process.StandardInput.BaseStream;
                _feeder = new Thread(() => Feed(pipe, input))
                {
                    IsBackground = true,
                    Name = "PlaybackDecoderFeed",
                };
                _feeder.Start();
            }
        }

        private void OnReportLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            if (ParseDuration(line) is { } duration)
            {
                // The first one is the input's. A length of zero is "not known".
                if (duration > 0)
                {
                    Interlocked.CompareExchange(ref _durationMs, duration, -1);
                }
                return;
            }

            if (line.Contains("Estimating duration from bitrate", StringComparison.Ordinal))
            {
                _durationIsEstimate = true;
                return;
            }

            if (ParseProblem(line) is { } problem)
            {
                lock (_reportGate)
                {
                    // The last few: a long stream can report a bad frame now and then and go on.
                    if (_problems.Count == 0 || _problems[^1] != problem)
                    {
                        _problems.Add(problem);
                        if (_problems.Count > 6)
                        {
                            _problems.RemoveAt(0);
                        }
                    }
                }
            }
        }

        /// <summary>Hands the live stream's bytes to the decoder until the stream ends or the decoder is gone.</summary>
        private void Feed(AudioPipe pipe, Stream input)
        {
            try
            {
                while (!_disposed)
                {
                    if (pipe.TryRead(out var chunk, millisecondsTimeout: 250) && chunk is not null)
                    {
                        input.Write(chunk, 0, chunk.Length);
                        input.Flush();
                    }
                    else if (pipe.IsCompleted)
                    {
                        break;
                    }
                }
            }
            catch (Exception)
            {
                // The decoder was closed or ended: nobody is left to feed.
            }

            try
            {
                // The end of the stream for the decoder: it writes out what it holds and ends.
                input.Dispose();
            }
            catch (Exception)
            {
                // Already closed with the process.
            }
        }

        /// <summary>The id of the decoder's process. For tests: which process this reader started.</summary>
        internal int DecoderId { get; }

        public override AudioFormat Format => _sound.Format;

        public override long? DurationMs => Interlocked.Read(ref _durationMs) is var ms && ms > 0 ? ms : null;

        public override bool DurationIsEstimate => _durationIsEstimate;

        public override string? Failure => _failure;

        public override int Read(Span<byte> buffer)
        {
            if (_ended)
            {
                return 0;
            }

            var read = _sound.Read(buffer);
            return read > 0 ? read : End();
        }

        /// <summary>The end of the decoder's output. A decoder that ended with an error says why.</summary>
        private int End()
        {
            _ended = true;
            _failure = _sound.Failure;
            if (_disposed)
            {
                return 0;
            }

            try
            {
                // The exit code, and the last of the report: WaitForExit with no limit also
                // waits until the report has been read to its end.
                if (_process.WaitForExit(3000))
                {
                    _process.WaitForExit();
                    if (_process.ExitCode != 0 && _failure is null)
                    {
                        string text;
                        lock (_reportGate)
                        {
                            text = string.Join(" ", _problems);
                        }
                        _failure = text.Length > 0 ? text : $"The decoder ended with code {_process.ExitCode}.";
                    }
                }
            }
            catch (InvalidOperationException)
            {
                // Disposed while this waited: a stop or a seek.
            }

            return 0;
        }

        public override void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill();
                }
            }
            catch (Exception)
            {
                // Already gone.
            }

            // The feeder ends at its next look at the flag, or at once on its failed write.
            _feeder?.Join(TimeSpan.FromSeconds(1));
            _process.Dispose();
        }
    }
}
