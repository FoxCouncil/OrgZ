// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OrgZ.Services.AudioOutput;
using OrgZ.ViewModels;
using OrgZ.Views;

namespace OrgZ.Tests.Ux;

/// <summary>
/// An output for the window's own audio bus that keeps what it is given and makes no sound.
/// It is no clock, so the bus keeps real time, as it does in the app with no device in use.
/// The left channel of every frame is kept: with <see cref="CountingSound"/> that is the
/// number of the frame, so a test can say which part of which sound was heard.
/// </summary>
internal sealed class HeardSink : IAudioSink
{
    private readonly object _gate = new();
    private readonly List<int> _sinceFlush = [];
    private readonly List<int> _everything = [];

    public string Id => "heard";
    public string DisplayName => "Heard";
    public AudioFormat? CurrentFormat { get; private set; }
    public float Volume { get; set; } = 1f;
    public bool IsMuted { get; set; }
    public bool IsOpen => CurrentFormat.HasValue;
    public bool ProvidesClock => false;

    public int Flushes { get; private set; }

    /// <summary>How often it was waited for until it had played everything out.</summary>
    public int Drains { get; private set; }

    /// <summary>How much sound it says it holds.</summary>
    public TimeSpan Depth { get; set; }

    public TimeSpan QueueDepth => Depth;

    /// <summary>The left samples since the outputs were last emptied (a stop, a seek, a new sound).</summary>
    public List<int> SinceFlush()
    {
        lock (_gate)
        {
            return [.. _sinceFlush];
        }
    }

    /// <summary>Every left sample since the start, emptied or not.</summary>
    public List<int> Everything()
    {
        lock (_gate)
        {
            return [.. _everything];
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _everything.Count;
            }
        }
    }

    public void Open(AudioFormat format) => CurrentFormat = format;

    public void Close() => CurrentFormat = null;

    public void Write(ReadOnlySpan<byte> pcm)
    {
        var format = CurrentFormat!.Value;
        Assert.Equal((2, 32), (format.Channels, format.BitsPerSample));

        lock (_gate)
        {
            for (var at = 0; at + 8 <= pcm.Length; at += 8)
            {
                var left = BinaryPrimitives.ReadInt32LittleEndian(pcm[at..]);
                _sinceFlush.Add(left);
                _everything.Add(left);
            }
        }
    }

    public void Pause()
    {
    }

    public void Resume()
    {
    }

    public void Flush()
    {
        lock (_gate)
        {
            Flushes++;
            _sinceFlush.Clear();
        }
    }

    public void Drain() => Drains++;

    public void Dispose() => Close();
}

/// <summary>
/// Sound whose every frame holds its own number: frame n of a sound that starts at
/// <c>first</c> holds <c>first + n</c> on the left and the same, negative, on the right, as
/// 24-bit samples. Played with nothing changed, it reaches an output as
/// <see cref="AsHeard"/>(first + n).
/// </summary>
internal static class CountingSound
{
    public const int Rate = 8000;

    /// <summary>The left sample an output gets for frame number <paramref name="frame"/>: the 24-bit value in the top of 32 bits.</summary>
    public static int AsHeard(int frame) => frame << 8;

    /// <summary>The run of left samples an output gets for <paramref name="count"/> frames from number <paramref name="first"/>.</summary>
    public static List<int> AsHeard(int first, int count) => [.. Enumerable.Range(first, count).Select(frame => AsHeard(frame))];

    public static void WriteFrames(Span<byte> destination, int first, int count)
    {
        for (var i = 0; i < count; i++)
        {
            Write24(destination[(i * 6)..], first + i);
            Write24(destination[((i * 6) + 3)..], -(first + i));
        }
    }

    private static void Write24(Span<byte> destination, int value)
    {
        destination[0] = (byte)value;
        destination[1] = (byte)(value >> 8);
        destination[2] = (byte)(value >> 16);
    }

    /// <summary>The header of a WAV with this sound. <paramref name="dataBytes"/> of all ones is a stream with no known end.</summary>
    public static byte[] WavHeader(uint dataBytes)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(dataBytes == uint.MaxValue ? uint.MaxValue : 36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(Rate);
        writer.Write(Rate * 6);
        writer.Write((short)6);
        writer.Write((short)24);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>The bytes of a WAV file of <paramref name="seconds"/> of this sound, from frame number <paramref name="first"/>.</summary>
    public static byte[] Wav(double seconds, int first = 0)
    {
        var frames = (int)(Rate * seconds);
        var header = WavHeader((uint)(frames * 6));
        var bytes = new byte[header.Length + (frames * 6)];
        header.CopyTo(bytes, 0);
        WriteFrames(bytes.AsSpan(header.Length), first, frames);
        return bytes;
    }

    /// <summary>A library item for a WAV file of this sound that the method writes to <paramref name="path"/>.</summary>
    public static MediaItem Track(string path, string title, double seconds, int first = 0, string artist = "Fox Council", string album = "First Light", uint number = 1)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Wav(seconds, first));
        return new MediaItem
        {
            Id = path,
            Kind = MediaKind.Music,
            Title = title,
            Artist = artist,
            Album = album,
            Track = number,
            // The Music view lists the newest first: a lower number is a newer track, so
            // the list shows the tracks in the order of their numbers.
            DateAdded = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local).AddMinutes(-(int)number),
            FilePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".wav",
            Duration = TimeSpan.FromSeconds(seconds),
            SampleRate = Rate,
            AudioChannels = 2,
            IsAnalyzed = true,
        };
    }
}

/// <summary>
/// A radio station on this computer only. It sends <see cref="CountingSound"/> as a WAV
/// stream with no end, at twice the speed it plays after a first burst, as a real station
/// does; and it puts track titles in the stream the way SHOUTcast and Icecast do (ICY
/// metadata blocks) when it was asked for them.
/// </summary>
internal sealed class LoopbackStation : IDisposable
{
    private const int MetaInterval = 4800;   // a tenth of a second of sound

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly int _firstFrame;
    private readonly bool _titles;
    private readonly List<TcpClient> _clients = [];
    private volatile bool _stopped;
    private int _connections;
    private int _open;

    public LoopbackStation(int firstFrame = 0, bool titles = true)
    {
        _firstFrame = firstFrame;
        _titles = titles;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(Accept) { IsBackground = true, Name = "TestStation" }.Start();
    }

    public int Port { get; }

    public string Url => $"http://127.0.0.1:{Port}/live";

    /// <summary>What the station plays now. A change goes out with the next metadata block.</summary>
    public string Title { get; set; } = "";

    /// <summary>The station sends bytes with no end that are not sound in any form, under the same content type.</summary>
    public bool NotSound { get; init; }

    /// <summary>How many listeners have tuned in since the start.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>How many listeners are tuned in now.</summary>
    public int Open => Volatile.Read(ref _open);

    private void Accept()
    {
        while (!_stopped)
        {
            TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch (Exception)
            {
                return;
            }

            lock (_clients)
            {
                _clients.Add(client);
            }
            new Thread(() => Serve(client)) { IsBackground = true, Name = "TestStationListener" }.Start();
        }
    }

    private void Serve(TcpClient client)
    {
        var counted = false;
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
                if (string.IsNullOrEmpty(reader.ReadLine()))
                {
                    return;
                }
                while (!string.IsNullOrEmpty(reader.ReadLine()))
                {
                }

                Interlocked.Increment(ref _connections);
                Interlocked.Increment(ref _open);
                counted = true;

                var head = "HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nicy-name: Test Station\r\n" + (_titles ? $"icy-metaint: {MetaInterval}\r\n" : "") + "Connection: close\r\n\r\n";
                stream.Write(Encoding.ASCII.GetBytes(head));

                // The body: the WAV header, then frames with no end. Every MetaInterval bytes
                // of the body, a metadata block.
                var pending = new MemoryStream();
                if (!NotSound)
                {
                    pending.Write(CountingSound.WavHeader(uint.MaxValue));
                }

                var frame = _firstFrame;
                string? sentTitle = null;
                var clock = Stopwatch.StartNew();
                long framesSent = 0;

                while (!_stopped)
                {
                    while (pending.Length < MetaInterval)
                    {
                        var frames = new byte[600 * 6];
                        if (!NotSound)
                        {
                            CountingSound.WriteFrames(frames, frame, 600);
                        }
                        frame += 600;
                        pending.Write(frames);
                    }

                    var all = pending.ToArray();
                    stream.Write(all, 0, MetaInterval);
                    pending = new MemoryStream();
                    pending.Write(all, MetaInterval, all.Length - MetaInterval);
                    framesSent += MetaInterval / 6;

                    if (_titles)
                    {
                        var title = Title;
                        if (title != sentTitle)
                        {
                            sentTitle = title;
                            var text = Encoding.UTF8.GetBytes($"StreamTitle='{title}';");
                            var blocks = (text.Length + 15) / 16;
                            var meta = new byte[1 + (blocks * 16)];
                            meta[0] = (byte)blocks;
                            text.CopyTo(meta, 1);
                            stream.Write(meta);
                        }
                        else
                        {
                            stream.WriteByte(0);
                        }
                    }

                    stream.Flush();

                    // Three seconds at once, then twice the speed the sound plays.
                    var ahead = (framesSent / (double)CountingSound.Rate) - 3.0 - (clock.Elapsed.TotalSeconds * 2.0);
                    if (ahead > 0)
                    {
                        Thread.Sleep(TimeSpan.FromSeconds(Math.Min(ahead / 2.0, 0.05)));
                    }
                }
            }
        }
        catch (Exception)
        {
            // The listener went away.
        }
        finally
        {
            if (counted)
            {
                Interlocked.Decrement(ref _open);
            }
        }
    }

    public void Dispose()
    {
        _stopped = true;
        _listener.Stop();
        lock (_clients)
        {
            foreach (var client in _clients)
            {
                client.Dispose();
            }
        }
    }
}

/// <summary>
/// An Ogg station on this computer only. It sends whole Ogg files one after the other on one
/// connection, as a real one does at each change of track: the first at once, and each next
/// one when the test says so. The connection stays open after the last.
/// </summary>
internal sealed class LoopbackOggStation : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly byte[][] _tracks;
    private readonly SemaphoreSlim _next = new(0);
    private readonly CancellationTokenSource _stop = new();

    public LoopbackOggStation(params byte[][] tracks)
    {
        _tracks = tracks;
        _listener.Start();
        new Thread(Serve) { IsBackground = true, Name = "TestOggStation" }.Start();
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/live.ogg";

    /// <summary>The station goes to its next track.</summary>
    public void NextTrack() => _next.Release();

    private void Serve()
    {
        try
        {
            using var client = _listener.AcceptTcpClient();
            var stream = client.GetStream();
            var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
            while (!string.IsNullOrEmpty(reader.ReadLine()))
            {
            }

            stream.Write("HTTP/1.1 200 OK\r\nContent-Type: application/ogg\r\nicy-name: Test Station\r\nConnection: close\r\n\r\n"u8);
            for (var track = 0; track < _tracks.Length; track++)
            {
                if (track > 0)
                {
                    _next.Wait(_stop.Token);
                }
                stream.Write(_tracks[track]);
                stream.Flush();
            }

            _stop.Token.WaitHandle.WaitOne();
        }
        catch (Exception)
        {
            // The listener went away, or the test is over.
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}

/// <summary>
/// The real main window with playback on: the app's own view model, engine and audio bus,
/// and a <see cref="HeardSink"/> as the one output. Everything a test does here runs on the
/// UI thread, as a person's click does; <see cref="Until"/> lets the window go on working
/// while the test waits.
/// </summary>
internal sealed class PlaybackWindow(MainWindow window, HeardSink sink)
{
    public MainWindow Window { get; } = window;

    public MainWindowViewModel Vm { get; } = window.ViewModel;

    public HeardSink Sink { get; } = sink;

    /// <summary>Opens the window on <paramref name="view"/> with <paramref name="items"/> as its library and runs <paramref name="body"/> in it.</summary>
    public static Task RunAsync(UxSession session, IReadOnlyList<MediaItem> items, string view, Action<PlaybackWindow> body)
        => session.WithWindowAsync(() =>
        {
            var window = new MainWindow(screenshotMode: true);
            var vm = window.ViewModel;
            vm.SetItems(items);
            vm.SelectedSidebarItem = vm.LibraryItems.First(item => item.ViewConfigKey == view);
            vm.RefreshView();
            vm.UpdateData();
            return window;
        }, window =>
        {
            var main = (MainWindow)window;
            var sink = new HeardSink();
            main.ViewModel.EnablePlaybackForTests();
            main.ViewModel._audioOutput.Bus.Add(sink);
            body(new PlaybackWindow(main, sink));
            return 0;
        });

    /// <summary>Lets the window work until <paramref name="done"/> is true. Fails the test after <paramref name="seconds"/>.</summary>
    public void Until(Func<bool> done, string what, double seconds = 15)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            if (done())
            {
                return;
            }
            Assert.True(clock.Elapsed.TotalSeconds < seconds, $"waited {seconds} s for {what}");
            Thread.Sleep(5);
        }
    }

    /// <summary>Lets the window work for a time.</summary>
    public void For(int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// True when the player's display (the panel at the top of the window) shows this text
    /// where a person can see it. The rows of the list are not the display.
    /// </summary>
    public bool Shows(string text)
    {
        Dispatcher.UIThread.RunJobs();
        var displays = Window.GetVisualDescendants().OfType<OrgZ.Controls.LcdDisplay>().ToList();
        Assert.NotEmpty(displays);
        return displays.SelectMany(display => display.GetVisualDescendants().OfType<TextBlock>()).Any(block => block.Text == text && block.IsEffectivelyVisible);
    }

    /// <summary>The text of the status line at the bottom of the window.</summary>
    public string Status
    {
        get
        {
            Dispatcher.UIThread.RunJobs();
            return Vm.StatusBar.MainStatus ?? "";
        }
    }
}
