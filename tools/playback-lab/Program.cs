// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using LibVLCSharp.Shared;
using OrgZ.Services;
using OrgZ.Services.AudioOutput;
using OrgZ.Services.AudioVisualization;

namespace OrgZ.PlaybackLab;

/// <summary>
/// Measures an ffmpeg-fed playback engine against libVLC, through the audio bus of the app.
///
///   make &lt;folder&gt;                  writes the test files with ffmpeg
///   measure &lt;folder&gt; [--no-vlc]    runs every measurement and prints the tables
///   presets                        prints the equalizer presets libVLC has
///   http &lt;folder&gt; [--no-vlc]       plays a file from a web server on this computer: redirects, a seek
///
/// The test signal is a tone that rises 400 Hz each second from 200 Hz. The pitch of what
/// comes out after a seek says where in the file the engine landed.
/// </summary>
internal static class Program
{
    private const double Seconds = 10;
    private const double StartHz = 200;
    private const double HzPerSecond = 400;

    private static string _ffmpeg = "ffmpeg";
    private static string? _vlcFolder;

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern int setenv(string name, string value, int overwrite);

    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        var explicitFfmpeg = OptionValue(args, "--ffmpeg");
        _ffmpeg = explicitFfmpeg ?? BundledFfmpeg() ?? "ffmpeg";
        _vlcFolder = OptionValue(args, "--vlc");

        if (args.Length >= 2 && args[0] == "make")
        {
            return Make(args[1]);
        }

        if (args.Length >= 2 && args[0] == "measure")
        {
            return Measure(args[1], !args.Contains("--no-vlc"));
        }

        if (args.Length >= 1 && args[0] == "presets")
        {
            return Presets();
        }

        if (args.Length >= 2 && args[0] == "http")
        {
            return Http(args[1], !args.Contains("--no-vlc"));
        }

        Console.WriteLine("usage: PlaybackLab make <folder> | measure <folder> [--no-vlc] | presets   [--ffmpeg <path>] [--vlc <folder of libvlc>]");
        return 2;
    }

    /// <summary>The ffmpeg the app ships, next to this program, when the build put it there.</summary>
    private static string? BundledFfmpeg()
    {
        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var bundled = Path.Combine(AppContext.BaseDirectory, "tools", name);
        return File.Exists(bundled) ? bundled : null;
    }

    private static string? OptionValue(string[] args, string name)
    {
        var at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    // ── The test files ────────────────────────────────────────

    private static int Make(string folder)
    {
        Directory.CreateDirectory(folder);
        var tone = $"aevalsrc=0.5*sin(2*PI*({StartHz}*t+{HzPerSecond / 2}*t*t))";

        Ffmpeg("-f", "lavfi", "-i", $"{tone}:s=44100:d={Seconds}", "-ac", "2", "-c:a", "pcm_s16le", In(folder, "master-16-44.wav"));
        Ffmpeg("-f", "lavfi", "-i", $"{tone}:s=96000:d={Seconds}", "-ac", "2", "-c:a", "pcm_s24le", In(folder, "master-24-96.wav"));

        var m16 = In(folder, "master-16-44.wav");
        var m24 = In(folder, "master-24-96.wav");

        Ffmpeg("-i", m16, "-c:a", "libmp3lame", "-b:a", "192k", In(folder, "mp3-cbr.mp3"));
        Ffmpeg("-i", m16, "-c:a", "libmp3lame", "-q:a", "2", In(folder, "mp3-vbr.mp3"));
        Ffmpeg("-i", m16, "-c:a", "aac", "-b:a", "192k", In(folder, "aac.m4a"));
        Ffmpeg("-i", m16, "-c:a", "alac", In(folder, "alac-16-44.m4a"));
        Ffmpeg("-i", m16, "-c:a", "flac", In(folder, "flac-16-44.flac"));
        Ffmpeg("-i", m16, "-c:a", "libvorbis", "-q:a", "5", In(folder, "vorbis.ogg"));
        Ffmpeg("-i", m16, "-c:a", "libopus", "-b:a", "128k", In(folder, "opus.opus"));
        Ffmpeg("-i", m16, "-c:a", "wmav2", "-b:a", "192k", In(folder, "wma.wma"));
        Ffmpeg("-i", m24, "-c:a", "flac", In(folder, "flac-24-96.flac"));
        Ffmpeg("-i", m24, "-c:a", "alac", In(folder, "alac-24-96.m4a"));

        // An audiobook file: AAC with three chapters.
        var chapters = In(folder, "chapters.txt");
        File.WriteAllText(chapters, ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=3000\ntitle=One\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=3000\nEND=7000\ntitle=Two\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=7000\nEND=10000\ntitle=Three\n");
        Ffmpeg("-i", m16, "-i", chapters, "-map", "0:a", "-map_metadata", "1", "-c:a", "aac", "-b:a", "96k", "-f", "mp4", In(folder, "book.m4b"));

        // Two halves of one recording, for the join between two tracks.
        Ffmpeg("-i", m16, "-t", "5", "-c:a", "flac", In(folder, "join-a.flac"));
        Ffmpeg("-ss", "5", "-i", m16, "-c:a", "flac", In(folder, "join-b.flac"));
        Ffmpeg("-i", m16, "-t", "5", "-c:a", "libmp3lame", "-b:a", "192k", In(folder, "join-a.mp3"));
        Ffmpeg("-ss", "5", "-i", m16, "-c:a", "libmp3lame", "-b:a", "192k", In(folder, "join-b.mp3"));

        // A radio stream has no container around it.
        Ffmpeg("-i", m16, "-c:a", "aac", "-b:a", "128k", "-f", "adts", In(folder, "radio.aac"));

        Console.WriteLine($"made {Directory.GetFiles(folder).Length} files in {folder}");
        return 0;
    }

    private static string In(string folder, string name) => Path.Combine(folder, name);

    private static void Ffmpeg(params string[] arguments)
    {
        var info = new ProcessStartInfo(_ffmpeg) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in new[] { "-v", "error", "-y" }.Concat(arguments))
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg {string.Join(' ', arguments)} failed: {errors}");
        }
    }

    // ── The measurements ──────────────────────────────────────

    private sealed record FileUnderTest(string Name, int Rate, int MasterBits, bool Lossless);

    // The order matters to one number. With no real device the bus keeps time by itself, and
    // its clock was seen to hold the first sound for a second when the sample rate goes DOWN
    // from one file to the next (the first 44.1 kHz file after the 96 kHz ones, with either
    // engine). So the rates only go up here, but for the last file, which is there to show it.
    private static readonly FileUnderTest[] Files =
    [
        new("master-16-44.wav", 44100, 16, true),
        new("flac-16-44.flac", 44100, 16, true),
        new("alac-16-44.m4a", 44100, 16, true),
        new("mp3-cbr.mp3", 44100, 16, false),
        new("mp3-vbr.mp3", 44100, 16, false),
        new("aac.m4a", 44100, 16, false),
        new("book.m4b", 44100, 16, false),
        new("vorbis.ogg", 44100, 16, false),
        new("opus.opus", 48000, 16, false),
        new("master-24-96.wav", 96000, 24, true),
        new("flac-24-96.flac", 96000, 24, true),
        new("alac-24-96.m4a", 96000, 24, true),
        new("wma.wma", 44100, 16, false),
    ];

    private static int Measure(string folder, bool withVlc)
    {
        long beforeVlc = 0;
        Console.WriteLine($"system   {System.Runtime.InteropServices.RuntimeInformation.OSDescription} {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine($"ffmpeg   {_ffmpeg} ({new FileInfo(_ffmpeg).Length / 1048576.0:0.0} MB)");

        using var bus = new AudioSinkBus();
        var sink = new TimingSink();
        bus.Add(sink);

        Console.WriteLine();
        Console.WriteLine("ENGINE: ffmpeg process per track");
        Header();
        using (var engine = new FfmpegEngine(bus, _ffmpeg))
        {
            foreach (var file in Files)
            {
                Row(file, MeasureFfmpeg(engine, sink, In(folder, file.Name), file, folder));
            }

            Console.WriteLine();
            Joins(engine, sink, folder);
            Console.WriteLine();
            Radio(engine, sink, folder);
        }

        if (!withVlc)
        {
            return 0;
        }

        Console.WriteLine();
        LibVLC vlc;
        using (var self = Process.GetCurrentProcess())
        {
            beforeVlc = self.WorkingSet64;
        }
        var init = Stopwatch.StartNew();
        try
        {
            if (_vlcFolder is not null)
            {
                // libVLC looks for its plugins next to the program that loaded it. A copy in a
                // folder of its own is told where they are, before it starts. The variable is
                // set in the C library: on macOS the runtime's own setter comes too late.
                setenv("VLC_PLUGIN_PATH", Path.Combine(Path.GetDirectoryName(_vlcFolder.TrimEnd('/'))!, "plugins"), 1);
                Core.Initialize(_vlcFolder);
            }
            else
            {
                Core.Initialize();
            }
            vlc = new LibVLC();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ENGINE: libVLC is not available here ({ex.GetType().Name}: {ex.Message})");
            return 0;
        }
        init.Stop();

        Console.WriteLine($"ENGINE: libVLC {vlc.Version}   (load and start: {init.ElapsedMilliseconds} ms; this process held {beforeVlc / 1048576.0:0.0} MB before libVLC was loaded)");
        Header();
        using var player = new MediaPlayer(vlc) { Volume = 100 };
        using var tap = new AudioTap(bus);
        tap.Attach(player);

        foreach (var file in Files)
        {
            Row(file, MeasureVlc(vlc, player, sink, In(folder, file.Name), file, folder));
        }

        Console.WriteLine();
        VlcJoin(vlc, player, sink, folder, "join-a.flac", "join-b.flac");
        VlcJoin(vlc, player, sink, folder, "join-a.mp3", "join-b.mp3");
        Console.WriteLine();
        VlcRadio(vlc, player, sink, folder);

        player.Stop();
        vlc.Dispose();
        return 0;
    }

    private sealed record Result(double? StartMs, double? SeekMs, double? SeekErrorMs, int Bits, int Rate, long Frames, long ExpectedFrames, string Exact, double CpuMsPerSecond, double PeakMb);

    private static void Header()
    {
        Console.WriteLine($"{"file",-18} {"start ms",9} {"seek ms",8} {"seek err",9} {"out",9} {"frames +/-",11} {"same as master",-22} {"cpu ms/s",9} {"peak MB",8}");
    }

    private static void Row(FileUnderTest file, Result r)
    {
        static string Ms(double? value) => value is null ? "none" : value.Value.ToString("0");
        Console.WriteLine($"{file.Name,-18} {Ms(r.StartMs),9} {Ms(r.SeekMs),8} {Ms(r.SeekErrorMs),9} {r.Bits + "/" + r.Rate,9} {r.Frames - r.ExpectedFrames,11:+0;-0;0} {r.Exact,-22} {r.CpuMsPerSecond,9:0.0} {r.PeakMb,8:0.0}");
    }

    private const int Runs = 5;

    private static double? Median(List<double?> values)
    {
        var real = values.Where(v => v is not null && !double.IsNaN(v.Value)).Select(v => v!.Value).Order().ToList();
        return real.Count == 0 ? null : real[real.Count / 2];
    }

    private static Result MeasureFfmpeg(FfmpegEngine engine, TimingSink sink, string path, FileUnderTest file, string folder)
    {
        List<double?> starts = [];
        List<double?> seeks = [];
        List<double?> errors = [];
        var format = default(AudioFormat);

        for (var run = 0; run < Runs; run++)
        {
            sink.Arm();
            engine.Play(path, file.Rate);
            starts.Add(sink.WaitForFirstWrite(TimeSpan.FromSeconds(10)));

            Thread.Sleep(1200);
            var flushes = sink.Flushes;
            sink.Arm();
            engine.Seek(5000);
            seeks.Add(sink.WaitForFirstWrite(TimeSpan.FromSeconds(10), flushes));
            Thread.Sleep(400);
            var afterSeek = sink.Pcm();
            format = sink.CurrentFormat!.Value;
            engine.Stop();

            errors.Add(PositionMs(afterSeek, format) - 5000);
        }

        var start = Median(starts);
        var seek = Median(seeks);
        var landed = (Median(errors) ?? double.NaN) + 5000;

        // The whole file, as fast as the decoder goes: its cost, its length, its samples.
        var (pcm, cpu, peak) = DecodeAll(path, file.Rate);
        var frames = pcm.Length / 8;

        return new Result(start, seek, landed - 5000, format.BitsPerSample, format.SampleRate, frames, (long)(Seconds * file.Rate),
            Compare(pcm, 32, folder, file), cpu.TotalMilliseconds / Seconds, peak / 1048576.0);
    }

    private static (byte[] Pcm, TimeSpan Cpu, long PeakBytes) DecodeAll(string path, int rate)
    {
        var info = new ProcessStartInfo(_ffmpeg) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in new[] { "-v", "error", "-nostdin", "-i", path, "-vn", "-map", "0:a:0", "-ac", "2", "-ar", rate.ToString(), "-f", "s32le", "-acodec", "pcm_s32le", "pipe:1" })
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        using var all = new MemoryStream();
        var buffer = new byte[65536];
        long peak = 0;
        var cpu = TimeSpan.Zero;
        int read;
        while ((read = process.StandardOutput.BaseStream.Read(buffer, 0, buffer.Length)) > 0)
        {
            all.Write(buffer, 0, read);

            // Asked for while the process lives. After it ends Windows gives no peak, and
            // Linux and macOS give no processor time: the last answer in time is the one kept.
            try
            {
                process.Refresh();
                peak = Math.Max(peak, Math.Max(process.PeakWorkingSet64, process.WorkingSet64));
                cpu = process.TotalProcessorTime;
            }
            catch (InvalidOperationException)
            {
            }
        }
        process.WaitForExit();

        try
        {
            cpu = process.TotalProcessorTime;
        }
        catch (InvalidOperationException)
        {
        }

        return (all.ToArray(), cpu, peak);
    }

    private static Result MeasureVlc(LibVLC vlc, MediaPlayer player, TimingSink sink, string path, FileUnderTest file, string folder)
    {
        List<double?> starts = [];
        List<double?> seeks = [];
        List<double?> errors = [];
        var format = default(AudioFormat);

        for (var run = 0; run < Runs; run++)
        {
            using var media = new Media(vlc, path, FromType.FromPath);
            sink.Arm();
            player.Play(media);
            starts.Add(sink.WaitForFirstWrite(TimeSpan.FromSeconds(10)));

            Thread.Sleep(1200);
            var flushes = sink.Flushes;
            sink.Arm();
            player.Time = 5000;
            var seekMs = sink.WaitForFirstWrite(TimeSpan.FromSeconds(10), flushes);
            seeks.Add(seekMs);
            Thread.Sleep(400);
            var afterSeek = sink.Pcm();
            format = sink.CurrentFormat!.Value;
            StopAndWait(player);

            errors.Add(seekMs is null ? null : PositionMs(afterSeek, format) - 5000);
        }

        var start = Median(starts);
        var seek = Median(seeks);
        var landed = (Median(errors) ?? double.NaN) + 5000;

        // The whole file in real time: libVLC decodes at the speed it plays.
        using var whole = new Media(vlc, path, FromType.FromPath);
        using var ended = new ManualResetEventSlim();
        void OnEnd(object? s, EventArgs e) => ended.Set();
        player.EndReached += OnEnd;
        var own = Process.GetCurrentProcess();
        var cpuBefore = own.TotalProcessorTime;
        sink.Arm();
        player.Play(whole);
        ended.Wait(TimeSpan.FromSeconds(Seconds + 10));
        Thread.Sleep(600);
        own.Refresh();
        var cpu = own.TotalProcessorTime - cpuBefore;
        player.EndReached -= OnEnd;
        var pcm = sink.PcmSinceArm();
        format = sink.CurrentFormat!.Value;
        StopAndWait(player);
        own.Refresh();

        var frames = pcm.Length / format.BytesPerFrame;
        return new Result(start, seek, landed - 5000, format.BitsPerSample, format.SampleRate, frames, (long)(Seconds * format.SampleRate),
            Compare(pcm, format.BitsPerSample, folder, file), cpu.TotalMilliseconds / Seconds, own.WorkingSet64 / 1048576.0);
    }

    private static void StopAndWait(MediaPlayer player)
    {
        // Stop from another thread, as the app does: libVLC must not be stopped from its own callback thread.
        var done = Task.Run(player.Stop);
        done.Wait(TimeSpan.FromSeconds(5));
        Thread.Sleep(150);
    }

    /// <summary>
    /// Where in the test signal a piece of sound starts, in milliseconds. Read from the pitch
    /// of its second tenth of a second (the count of zero crossings): a decoder can give a
    /// short silence in place of its first frames after a seek, and that silence has no pitch.
    /// </summary>
    private static double PositionMs(byte[] pcm, AudioFormat format)
    {
        var window = format.SampleRate / 10;
        var bytesPerSample = format.BitsPerSample / 8;
        if (pcm.Length < 2 * window * format.BytesPerFrame)
        {
            return double.NaN;
        }

        var crossings = 0;
        var previous = 0;
        for (var frame = window; frame < 2 * window; frame++)
        {
            var at = frame * format.BytesPerFrame;
            var sample = bytesPerSample == 2 ? BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(at)) : BinaryPrimitives.ReadInt32LittleEndian(pcm.AsSpan(at)) >> 16;
            var sign = sample >= 0 ? 1 : -1;
            if (previous != 0 && sign != previous)
            {
                crossings++;
            }
            previous = sign;
        }

        var hertz = crossings / 2.0 / 0.1;
        var middle = (hertz - StartHz) / HzPerSecond;
        return (middle - 0.15) * 1000;
    }

    /// <summary>For a lossless file: are the samples that came out the samples of the master?</summary>
    private static string Compare(byte[] pcm, int outBits, string folder, FileUnderTest file)
    {
        if (!file.Lossless)
        {
            return "(lossy)";
        }

        var master = WavSamples(In(folder, file.MasterBits == 16 ? "master-16-44.wav" : "master-24-96.wav"), out var masterBits);
        var outBytes = outBits / 8;
        var count = Math.Min(pcm.Length / outBytes, master.Length);
        if (count == 0)
        {
            return "no sound";
        }

        long different = 0;
        long lowBitsUsed = 0;
        for (var i = 0; i < count; i++)
        {
            // Both as 32-bit: the master's value in the top bits.
            var want = master[i] << (32 - masterBits);
            var got = outBytes == 2 ? BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2)) << 16 : BinaryPrimitives.ReadInt32LittleEndian(pcm.AsSpan(i * 4));
            if (want != got)
            {
                different++;
            }
            if ((got & 0xFFFF) != 0)
            {
                lowBitsUsed++;
            }
        }

        if (different == 0)
        {
            return "yes, every sample";
        }

        return masterBits > outBits ? $"no: cut to {outBits} bits" : $"no: {different * 100.0 / count:0.0}% differ";
    }

    private static int[] WavSamples(string path, out int bits)
    {
        var bytes = File.ReadAllBytes(path);
        var at = 12;
        bits = 16;
        while (at + 8 <= bytes.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(bytes, at, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + 4));
            if (id == "fmt ")
            {
                bits = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(at + 8 + 14));
            }
            else if (id == "data")
            {
                var width = bits / 8;
                size = Math.Min(size, bytes.Length - at - 8);
                var samples = new int[size / width];
                for (var i = 0; i < samples.Length; i++)
                {
                    var p = at + 8 + (i * width);
                    samples[i] = width == 2 ? BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(p)) : bytes[p] | (bytes[p + 1] << 8) | ((sbyte)bytes[p + 2] << 16);
                }
                return samples;
            }
            at += 8 + size + (size & 1);
        }
        return [];
    }

    // ── The join between two tracks ───────────────────────────

    private static void Joins(FfmpegEngine engine, TimingSink sink, string folder)
    {
        Console.WriteLine("JOIN of two tracks that are one recording cut in two (ffmpeg)");
        foreach (var (a, b) in new[] { ("join-a.flac", "join-b.flac"), ("join-a.mp3", "join-b.mp3") })
        {
            // Next track started early: the pump goes from one decoder to the next.
            using var ended = new ManualResetEventSlim();
            void OnEnd() => ended.Set();
            engine.EndReached += OnEnd;
            sink.Arm();
            engine.Play(In(folder, a), 44100);
            Thread.Sleep(1000);
            engine.Preload(In(folder, b));
            ended.Wait(TimeSpan.FromSeconds(20));
            engine.EndReached -= OnEnd;
            var joined = sink.PcmSinceArm();
            engine.Stop();

            var master = WavSamples(In(folder, "master-16-44.wav"), out _);
            var frames = joined.Length / 8;
            var same = a.EndsWith(".flac") ? (SameAsMaster(joined, master) ? "every sample of the master, in order" : "NOT the master's samples") : "(lossy)";
            Console.WriteLine($"  {a} + {b}, next one started early : {frames - (master.Length / 2):+0;-0;0} frames against the master; {same}");

            // Next track started when the first has ended.
            using var first = new ManualResetEventSlim();
            void OnFirstEnd() => first.Set();
            engine.EndReached += OnFirstEnd;
            engine.Play(In(folder, a), 44100);
            first.Wait(TimeSpan.FromSeconds(20));
            engine.EndReached -= OnFirstEnd;
            var endedAt = Stopwatch.GetTimestamp();
            sink.Arm();
            engine.Play(In(folder, b), 44100);
            sink.WaitForFirstWrite(TimeSpan.FromSeconds(10));
            var gap = Stopwatch.GetElapsedTime(endedAt, sink.FirstWriteAt).TotalMilliseconds;
            engine.Stop();
            Console.WriteLine($"  {a} + {b}, next one started at the end  : {gap:0} ms of silence between them");
        }
    }

    private static bool SameAsMaster(byte[] pcm, int[] master)
    {
        if (pcm.Length / 4 != master.Length)
        {
            return false;
        }

        for (var i = 0; i < master.Length; i++)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(pcm.AsSpan(i * 4)) != master[i] << 16)
            {
                return false;
            }
        }
        return true;
    }

    private static void VlcJoin(LibVLC vlc, MediaPlayer player, TimingSink sink, string folder, string a, string b)
    {
        using var first = new Media(vlc, In(folder, a), FromType.FromPath);
        using var second = new Media(vlc, In(folder, b), FromType.FromPath);
        using var ended = new ManualResetEventSlim();
        long endedAt = 0;
        void OnEnd(object? s, EventArgs e)
        {
            endedAt = Stopwatch.GetTimestamp();
            ended.Set();
        }

        player.EndReached += OnEnd;
        player.Play(first);
        ended.Wait(TimeSpan.FromSeconds(20));
        player.EndReached -= OnEnd;

        sink.Arm();
        Task.Run(() => player.Play(second)).Wait(TimeSpan.FromSeconds(5));
        sink.WaitForFirstWrite(TimeSpan.FromSeconds(10));
        var gap = Stopwatch.GetElapsedTime(endedAt, sink.FirstWriteAt).TotalMilliseconds;
        StopAndWait(player);
        Console.WriteLine($"JOIN (libVLC) {a} + {b}, next one started at the end: {gap:0} ms of silence between them");
    }

    // ── A radio stream ────────────────────────────────────────

    /// <summary>Gives a file out at the speed a station sends it, after a first burst as a station gives.</summary>
    private sealed class StationStream(byte[] data, int bytesPerSecond, int burstBytes) : Stream
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private int _position;

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (true)
            {
                if (_position >= data.Length)
                {
                    return 0;
                }

                var allowed = burstBytes + (long)(_clock.Elapsed.TotalSeconds * bytesPerSecond);
                var ready = (int)Math.Min(Math.Min(allowed, data.Length) - _position, count);
                if (ready > 0)
                {
                    Array.Copy(data, _position, buffer, offset, ready);
                    _position += ready;
                    return ready;
                }

                Thread.Sleep(5);
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static readonly (string File, string Format, int BytesPerSecond)[] Stations = [("mp3-cbr.mp3", "mp3", 24000), ("radio.aac", "aac", 16000)];

    private static void Radio(FfmpegEngine engine, TimingSink sink, string folder)
    {
        Console.WriteLine("RADIO: bytes fed as a station sends them (ffmpeg reads its standard input). Time to the first sound, ms");
        Console.WriteLine($"  {"stream",-14} {"burst",-14} {"format found by ffmpeg",24} {"format told, low delay",24}");
        foreach (var (file, format, rate) in Stations)
        {
            var data = File.ReadAllBytes(In(folder, file));
            foreach (var (label, burst) in new[] { ("none", 0), ("2 s of bytes", rate * 2) })
            {
                sink.Arm();
                engine.PlayStream(new StationStream(data, rate, burst), null, 44100, lowDelay: false);
                var probed = sink.WaitForFirstWrite(TimeSpan.FromSeconds(15));
                engine.Stop();

                sink.Arm();
                engine.PlayStream(new StationStream(data, rate, burst), format, 44100, lowDelay: true);
                var told = sink.WaitForFirstWrite(TimeSpan.FromSeconds(15));
                engine.Stop();

                Console.WriteLine($"  {file,-14} {label,-14} {probed,24:0} {told,24:0}");
            }
        }
    }

    private static void VlcRadio(LibVLC vlc, MediaPlayer player, TimingSink sink, string folder)
    {
        Console.WriteLine("RADIO (libVLC through the app's pipe input). Time to the first sound, ms");
        Console.WriteLine($"  {"stream",-14} {"burst",-14} {"file-caching=300",24} {"file-caching=3000",24}");
        foreach (var (file, _, rate) in Stations)
        {
            var data = File.ReadAllBytes(In(folder, file));
            foreach (var (label, burst) in new[] { ("none", 0), ("2 s of bytes", rate * 2) })
            {
                var times = new List<double?>();
                foreach (var caching in new[] { 300, 3000 })
                {
                    var pipe = new AudioPipe();
                    using var stop = new CancellationTokenSource();
                    var station = new StationStream(data, rate, burst);
                    var feeder = Task.Run(() =>
                    {
                        var chunk = new byte[4096];
                        int read;
                        while (!stop.IsCancellationRequested && (read = station.Read(chunk, 0, chunk.Length)) > 0)
                        {
                            if (!pipe.Write(chunk.AsSpan(0, read).ToArray(), stop.Token))
                            {
                                break;
                            }
                        }
                        pipe.Complete();
                    });

                    using var input = new PipeMediaInput(pipe);
                    using var media = new Media(vlc, input);
                    media.AddOption($":file-caching={caching}");
                    sink.Arm();
                    player.Play(media);
                    times.Add(sink.WaitForFirstWrite(TimeSpan.FromSeconds(15)));
                    StopAndWait(player);
                    stop.Cancel();
                    feeder.Wait(TimeSpan.FromSeconds(2));
                }

                Console.WriteLine($"  {file,-14} {label,-14} {times[0],24:0} {times[1],24:0}");
            }
        }
    }

    // ── A file on a web server (a podcast episode) ────────────

    private static int Http(string folder, bool withVlc)
    {
        using var site = new LoopbackSite(File.ReadAllBytes(In(folder, "mp3-vbr.mp3")), "audio/mpeg");
        using var bus = new AudioSinkBus();
        var sink = new TimingSink();
        bus.Add(sink);

        Console.WriteLine("HTTP: mp3-vbr.mp3 from a web server on this computer");
        Console.WriteLine($"  {"engine",-8} {"redirects",9} {"start ms",9} {"seek ms",8} {"seek err",9}  requests of the seek");

        using (var engine = new FfmpegEngine(bus, _ffmpeg))
        {
            foreach (var hops in new[] { 0, 5, 12, 25 })
            {
                var url = site.Url(hops == 0 ? "/file" : $"/hop/{hops}");
                site.TakeRequests();
                sink.Arm();
                engine.Play(url, 44100);
                var start = sink.WaitForFirstWrite(TimeSpan.FromSeconds(10));

                Thread.Sleep(800);
                site.TakeRequests();
                var flushes = sink.Flushes;
                sink.Arm();
                engine.Seek(5000);
                var seek = sink.WaitForFirstWrite(TimeSpan.FromSeconds(10), flushes);
                Thread.Sleep(400);
                var error = seek is null ? double.NaN : PositionMs(sink.Pcm(), sink.CurrentFormat!.Value) - 5000;
                engine.Stop();
                Console.WriteLine($"  {"ffmpeg",-8} {hops,9} {start,9:0} {seek,8:0} {error,9:0}  {Ranges(site.TakeRequests())}");
            }
        }

        if (!withVlc)
        {
            return 0;
        }

        LibVLC vlc;
        try
        {
            if (_vlcFolder is not null)
            {
                setenv("VLC_PLUGIN_PATH", Path.Combine(Path.GetDirectoryName(_vlcFolder.TrimEnd('/'))!, "plugins"), 1);
                Core.Initialize(_vlcFolder);
            }
            else
            {
                Core.Initialize();
            }
            vlc = new LibVLC();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  libVLC is not available here ({ex.GetType().Name})");
            return 0;
        }

        using var player = new MediaPlayer(vlc) { Volume = 100 };
        using var tap = new AudioTap(bus);
        tap.Attach(player);

        foreach (var hops in new[] { 0, 5, 12, 25 })
        {
            var url = site.Url(hops == 0 ? "/file" : $"/hop/{hops}");
            using var media = new Media(vlc, url, FromType.FromLocation);
            site.TakeRequests();
            sink.Arm();
            player.Play(media);
            var start = sink.WaitForFirstWrite(TimeSpan.FromSeconds(10));

            double? seek = null;
            var error = double.NaN;
            if (start is not null)
            {
                Thread.Sleep(800);
                site.TakeRequests();
                var flushes = sink.Flushes;
                sink.Arm();
                player.Time = 5000;
                seek = sink.WaitForFirstWrite(TimeSpan.FromSeconds(10), flushes);
                Thread.Sleep(400);
                error = seek is null ? double.NaN : PositionMs(sink.Pcm(), sink.CurrentFormat!.Value) - 5000;
            }

            StopAndWait(player);
            Console.WriteLine($"  {"libVLC",-8} {hops,9} {start,9:0} {seek,8:0} {error,9:0}  {Ranges(site.TakeRequests())}");
        }

        vlc.Dispose();
        return 0;
    }

    private static string Ranges(List<string> requests)
    {
        var withRange = requests.Count(r => r.Contains('['));
        return $"{requests.Count} ({withRange} with a byte range)";
    }

    // ── The equalizer presets ─────────────────────────────────

    private static int Presets()
    {
        Core.Initialize();
        using var probe = new Equalizer();
        Console.WriteLine($"bands: {probe.BandCount}; presets: {probe.PresetCount}");
        Console.Write("band Hz:");
        for (uint band = 0; band < probe.BandCount; band++)
        {
            Console.Write(" " + probe.BandFrequency(band).ToString("0.#"));
        }
        Console.WriteLine();

        for (uint preset = 0; preset < probe.PresetCount; preset++)
        {
            using var eq = new Equalizer(preset);
            Console.Write($"{probe.PresetName(preset),-22} preamp {eq.Preamp,5:0.0} :");
            for (uint band = 0; band < eq.BandCount; band++)
            {
                Console.Write(" " + eq.Amp(band).ToString("0.0").PadLeft(6));
            }
            Console.WriteLine();
        }
        return 0;
    }
}
