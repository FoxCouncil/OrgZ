// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using OrgZ.Services.AudioOutput;

namespace OrgZ.PlaybackLab;

/// <summary>
/// The engine under study: one ffmpeg process per track decodes to 32-bit stereo PCM on its
/// standard output, and a pump thread hands that to the audio bus. The same shape as the
/// FLAC engine the app ships, with ffmpeg in place of the flac decoder.
///
/// A seek starts a new process at the new position. The next track can be started early
/// (<see cref="Preload"/>): its process fills its pipe and waits, and the pump goes on to it
/// at the end of the current one with no pause between the two.
/// </summary>
internal sealed class FfmpegEngine : IDisposable
{
    private readonly AudioSinkBus _bus;
    private readonly string _ffmpeg;
    private readonly object _lifecycle = new();

    private Process? _decoder;
    private Process? _next;
    private Thread? _pump;
    private CancellationTokenSource? _stop;
    private int _session;
    private string? _path;
    private int _sampleRate;

    /// <summary>Total processor time and peak memory of the decoders that have ended.</summary>
    public TimeSpan DecoderCpu { get; private set; }
    public long DecoderPeakBytes { get; private set; }

    public event Action? EndReached;

    public FfmpegEngine(AudioSinkBus bus, string ffmpeg)
    {
        _bus = bus;
        _ffmpeg = ffmpeg;
    }

    public void Play(string path, int sampleRate, long startMs = 0)
    {
        lock (_lifecycle)
        {
            KillLocked();
            _bus.FlushAll();
            _path = path;
            _sampleRate = sampleRate;
            _bus.SetFormat(Format(sampleRate));
            _decoder = Start(FileArguments(path, sampleRate, startMs), null);
            StartPumpLocked();
        }
    }

    /// <summary>Plays bytes as they arrive (a radio stream): they go to the decoder's standard input.</summary>
    public void PlayStream(Stream source, string? inputFormat, int sampleRate, bool lowDelay)
    {
        lock (_lifecycle)
        {
            KillLocked();
            _bus.FlushAll();
            _path = null;
            _sampleRate = sampleRate;
            _bus.SetFormat(Format(sampleRate));

            List<string> arguments = ["-v", "error"];
            if (lowDelay)
            {
                // No probe size here: ffmpeg would wait for that many bytes, which on a
                // stream at 24 kB a second is more than a second of silence.
                arguments.AddRange(["-fflags", "nobuffer", "-analyzeduration", "0"]);
            }
            if (inputFormat is not null)
            {
                arguments.AddRange(["-f", inputFormat]);
            }
            arguments.AddRange(["-i", "pipe:0"]);
            arguments.AddRange(OutputArguments(sampleRate));

            _decoder = Start(arguments, source);
            StartPumpLocked();
        }
    }

    public void Seek(long ms)
    {
        lock (_lifecycle)
        {
            if (_path is null)
            {
                return;
            }

            KillLocked();
            _bus.FlushAll();
            _decoder = Start(FileArguments(_path, _sampleRate, ms), null);
            StartPumpLocked();
        }
    }

    /// <summary>Starts the decoder of the next track now. It must have the sample rate of the current one.</summary>
    public void Preload(string path)
    {
        lock (_lifecycle)
        {
            _next = Start(FileArguments(path, _sampleRate, 0), null);
        }
    }

    public void Stop()
    {
        lock (_lifecycle)
        {
            KillLocked();
            _bus.FlushAll();
        }
    }

    private static AudioFormat Format(int sampleRate) => new()
    {
        SampleRate = sampleRate,
        Channels = 2,
        BitsPerSample = 32,
        Encoding = AudioSampleEncoding.PcmSigned,
    };

    private static List<string> FileArguments(string path, int sampleRate, long startMs)
    {
        List<string> arguments = ["-v", "error", "-nostdin"];
        if (startMs > 0)
        {
            // Before the input: ffmpeg goes to the place in the file and decodes from there.
            arguments.AddRange(["-ss", (startMs / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)]);
        }
        arguments.AddRange(["-i", path]);
        arguments.AddRange(OutputArguments(sampleRate));
        return arguments;
    }

    private static string[] OutputArguments(int sampleRate)
        => ["-vn", "-sn", "-dn", "-map", "0:a:0", "-ac", "2", "-ar", sampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture), "-f", "s32le", "-acodec", "pcm_s32le", "pipe:1"];

    private Process Start(List<string> arguments, Stream? standardInput)
    {
        var info = new ProcessStartInfo(_ffmpeg)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        var process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg did not start");
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                Console.Error.WriteLine("    ffmpeg: " + e.Data);
            }
        };
        process.BeginErrorReadLine();

        if (standardInput is not null)
        {
            var feeder = new Thread(() =>
            {
                try
                {
                    standardInput.CopyTo(process.StandardInput.BaseStream, 4096);
                    process.StandardInput.Close();
                }
                catch (Exception)
                {
                    // The decoder went away first: a stop or a seek.
                }
            })
            {
                IsBackground = true,
                Name = "LabFfmpegFeeder",
            };
            feeder.Start();
        }

        return process;
    }

    private void StartPumpLocked()
    {
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        var session = ++_session;
        var first = _decoder!;
        var frameBytes = 8;
        var chunkBytes = Math.Max(frameBytes, _sampleRate / 20 * frameBytes);

        _pump = new Thread(() => Pump(first, session, chunkBytes, token))
        {
            IsBackground = true,
            Name = "LabFfmpegPump",
            Priority = ThreadPriority.AboveNormal,
        };
        _pump.Start();
    }

    private void Pump(Process process, int session, int chunkBytes, CancellationToken token)
    {
        var buffer = new byte[chunkBytes];
        try
        {
            while (true)
            {
                var output = process.StandardOutput.BaseStream;
                var filled = 0;

                while (!token.IsCancellationRequested)
                {
                    var read = output.Read(buffer, filled, buffer.Length - filled);
                    if (read <= 0)
                    {
                        break;
                    }

                    filled += read;
                    var whole = filled - (filled % 8);
                    if (whole > 0)
                    {
                        _bus.Write(buffer.AsSpan(0, whole));
                        filled -= whole;
                        if (filled > 0)
                        {
                            Array.Copy(buffer, whole, buffer, 0, filled);
                        }
                    }
                }

                if (token.IsCancellationRequested)
                {
                    return;
                }

                Account(process);

                // A stop or a seek holds the lock while it waits for this thread to end, so
                // the lock is asked for in short tries with a look at the token between them.
                Process? next;
                while (!Monitor.TryEnter(_lifecycle, 20))
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }
                }

                try
                {
                    if (session != _session)
                    {
                        return;
                    }

                    next = _next;
                    _next = null;
                    if (next is not null)
                    {
                        _decoder = next;
                    }
                }
                finally
                {
                    Monitor.Exit(_lifecycle);
                }

                if (next is null)
                {
                    break;
                }

                // The next track: no drain and no flush, so its first sample follows the last one.
                process = next;
            }

            _bus.DrainAll();
            if (session == _session)
            {
                EndReached?.Invoke();
            }
        }
        catch (Exception)
        {
            // A stop or a seek closed the pipe under the read.
        }
    }

    private void Account(Process process)
    {
        try
        {
            process.WaitForExit(2000);
            DecoderCpu += process.TotalProcessorTime;
            DecoderPeakBytes = Math.Max(DecoderPeakBytes, process.PeakWorkingSet64);
        }
        catch (Exception)
        {
        }
    }

    private void KillLocked()
    {
        _session++;
        _stop?.Cancel();
        var pump = _pump;
        foreach (var process in new[] { _decoder, _next })
        {
            if (process is null)
            {
                continue;
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }
                process.Dispose();
            }
            catch (Exception)
            {
            }
        }
        _decoder = null;
        _next = null;
        _pump = null;
        _stop = null;

        // The pump can be inside a write to the bus, which takes up to one chunk of real
        // time. The caller flushes next; a write that lands after the flush would be heard
        // as a piece of the old position at the new one. So the pump ends first.
        if (pump is not null && pump != Thread.CurrentThread)
        {
            pump.Join(2000);
        }
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            KillLocked();
        }
    }
}
