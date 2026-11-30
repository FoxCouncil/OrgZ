// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using System.Globalization;
using OrgZ.Services.AudioOutput;

namespace OrgZ.Services;

/// <summary>
/// A file decoded by an ffmpeg process. ffmpeg writes 32-bit stereo PCM at the file's own
/// sample rate to its standard output. A lossless file comes out sample for sample (a 16-bit
/// sample in the top 16 bits, a 24-bit one in the top 24), so nothing is lost on the way to
/// the output.
/// </summary>
public sealed class FfmpegSource : PlaybackSource
{
    private readonly string _input;
    private readonly int _sampleRate;

    /// <param name="input">A file path.</param>
    /// <param name="sampleRate">The sample rate of the sound, in hertz. The PCM is asked for at this rate.</param>
    public FfmpegSource(string input, int sampleRate)
    {
        ArgumentException.ThrowIfNullOrEmpty(input);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        _input = input;
        _sampleRate = sampleRate;
    }

    /// <summary>True when an ffmpeg program is there to run: the bundled one, or one on the path.</summary>
    public static bool IsAvailable => ExecutableResolver.Find("ffmpeg") != null;

    public override string Describe() => Path.GetFileName(_input);

    public override PcmReader Open(long startMs)
    {
        var ffmpeg = ExecutableResolver.Find("ffmpeg") ?? throw new InvalidOperationException("The ffmpeg decoder was not found: not in the app's tools folder and not on the path.");

        var info = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        info.ArgumentList.Add("-v");
        info.ArgumentList.Add("error");
        info.ArgumentList.Add("-nostdin");

        if (startMs > 0)
        {
            // Before the input: ffmpeg goes to the place in the file and decodes from there,
            // and drops the samples before the exact position.
            info.ArgumentList.Add("-ss");
            info.ArgumentList.Add((startMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture));
        }

        info.ArgumentList.Add("-i");
        info.ArgumentList.Add(_input);

        // The first audio stream only: no cover picture, no subtitles, no data.
        foreach (var argument in new[] { "-vn", "-sn", "-dn", "-map", "0:a:0", "-ac", "2", "-ar", _sampleRate.ToString(CultureInfo.InvariantCulture), "-f", "s32le", "-acodec", "pcm_s32le", "pipe:1" })
        {
            info.ArgumentList.Add(argument);
        }

        var process = Process.Start(info) ?? throw new InvalidOperationException("The ffmpeg decoder did not start.");
        return new Reader(process, _sampleRate);
    }

    private sealed class Reader : PcmReader
    {
        private readonly Process _process;
        private readonly Stream _output;
        private readonly object _errorGate = new();
        private readonly System.Text.StringBuilder _errors = new();
        private volatile bool _disposed;
        private string? _failure;

        public Reader(Process process, int sampleRate)
        {
            _process = process;
            _output = process.StandardOutput.BaseStream;
            Format = new AudioFormat { SampleRate = sampleRate, Channels = 2, BitsPerSample = 32, Encoding = AudioSampleEncoding.PcmSigned };

            // The error stream is read as it comes: a decoder with a full error pipe stops.
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    lock (_errorGate)
                    {
                        if (_errors.Length < 2000)
                        {
                            _errors.AppendLine(e.Data.Trim());
                        }
                    }
                }
            };
            process.BeginErrorReadLine();
        }

        public override AudioFormat Format { get; }

        public override string? Failure => _failure;

        public override int Read(Span<byte> buffer)
        {
            var read = _output.Read(buffer);
            if (read > 0 || _disposed)
            {
                return read;
            }

            // The end of the output. A decoder that ended with an error says why.
            try
            {
                _process.WaitForExit(2000);
                if (_process.HasExited && _process.ExitCode != 0)
                {
                    string text;
                    lock (_errorGate)
                    {
                        text = _errors.ToString().Trim();
                    }
                    _failure = text.Length > 0 ? text : $"The decoder ended with code {_process.ExitCode}.";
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

            _process.Dispose();
        }
    }
}
