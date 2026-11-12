// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using OrgZ.Converters;

namespace OrgZ.Tests.Ux;

/// <summary>
/// Remote pictures (podcast covers) are kept in memory up to a limit; a picture pushed out
/// by newer ones is let go. The tests use real <see cref="Image"/> controls and a picture
/// server on this computer, and ask the runtime whether a pushed-out picture still exists.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class RemoteImageCacheTests : IDisposable
{
    /// <summary>More than the cache keeps (300), so the first pictures of a round are pushed out.</summary>
    private const int MoreThanTheCacheKeeps = 340;

    private readonly UxSession _session = new();
    private readonly PictureServer _server = new();

    public void Dispose()
    {
        _server.Dispose();
        _session.Dispose();
    }

    /// <summary>Answers every request with one small PNG.</summary>
    private sealed class PictureServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private int _requests;

        public PictureServer()
        {
            _listener.Start(backlog: 64);
            _ = Task.Run(AcceptAsync);
        }

        public byte[] Picture { get; set; } = [];

        public int Requests => _requests;

        public string Url(string name) => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/{name}.png";

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var request = new StringBuilder();
                    var buffer = new byte[2048];
                    while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer);
                        if (read == 0)
                        {
                            return;
                        }

                        request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    Interlocked.Increment(ref _requests);
                    var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: {Picture.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head);
                    await stream.WriteAsync(Picture);
                }
                catch (Exception ex) when (ex is IOException or SocketException)
                {
                    // The client went away.
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }

    /// <summary>
    /// Puts a copy of each picture where the app keeps the ones it has downloaded before.
    /// The test host draws nothing, so it cannot write these the way the app does.
    /// </summary>
    private static void PutOnDisk(IEnumerable<string> urls, byte[] picture)
    {
        foreach (var url in urls)
        {
            var path = RemoteImage.DiskCachePath(url);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, picture);
        }
    }

    /// <summary>
    /// Shows each address in an Image of its own, waits until every picture is there, then
    /// takes the pictures off the Images again. Returns references that do not keep the
    /// pictures alive. Not inlined: a reference left in the caller's frame would keep them.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> ShowAndLetGo(IReadOnlyList<string> urls)
    {
        var images = urls.Select(_ => new Image()).ToList();
        for (var i = 0; i < urls.Count; i++)
        {
            RemoteImage.SetUrl(images[i], urls[i]);
        }

        var limit = Environment.TickCount64 + 60_000;
        while (images.Any(image => image.Source is null) && Environment.TickCount64 < limit)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }

        var missing = images.Count(image => image.Source is null);
        Assert.True(missing == 0, $"{missing} of {urls.Count} pictures did not arrive");

        var pictures = images.Select(image => new WeakReference(image.Source)).ToList();
        foreach (var image in images)
        {
            RemoteImage.SetUrl(image, null);
        }

        Dispatcher.UIThread.RunJobs();
        return pictures;
    }

    private static async Task<int> StillAliveAsync(List<WeakReference> pictures)
    {
        for (var attempt = 0; attempt < 10 && pictures.Any(p => p.IsAlive); attempt++)
        {
            await HeadlessUi.RunAsync(() => Dispatcher.UIThread.RunJobs());
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        return pictures.Count(p => p.IsAlive);
    }

    /// <summary>A picture the app has on disk from an earlier session: the usual case after the first start.</summary>
    [Fact]
    public async Task A_picture_from_disk_that_is_pushed_out_of_the_cache_is_let_go()
    {
        var run = Guid.NewGuid().ToString("N")[..8];
        var first = Enumerable.Range(0, MoreThanTheCacheKeeps).Select(i => _server.Url($"{run}-a{i}")).ToList();
        var later = Enumerable.Range(0, MoreThanTheCacheKeeps).Select(i => _server.Url($"{run}-b{i}")).ToList();

        var early = await HeadlessUi.RunAsync(() =>
        {
            PutOnDisk(first.Concat(later), [0x89, 0x50, 0x4E, 0x47]);

            var shown = ShowAndLetGo(first);
            ShowAndLetGo(later);        // pushes the first ones out of memory
            return shown.Take(30).ToList();
        });

        Assert.Equal(0, _server.Requests);
        Assert.Equal(0, await StillAliveAsync(early));
    }

    [Fact]
    public async Task A_picture_from_the_server_that_is_pushed_out_of_the_cache_is_let_go()
    {
        var run = Guid.NewGuid().ToString("N")[..8];
        var first = Enumerable.Range(0, MoreThanTheCacheKeeps).Select(i => _server.Url($"{run}-c{i}")).ToList();
        var later = Enumerable.Range(0, MoreThanTheCacheKeeps).Select(i => _server.Url($"{run}-d{i}")).ToList();

        var early = await HeadlessUi.RunAsync(() =>
        {
            _server.Picture = [0x89, 0x50, 0x4E, 0x47];

            var shown = ShowAndLetGo(first);
            ShowAndLetGo(later);
            return shown.Take(30).ToList();
        });

        Assert.Equal(2 * MoreThanTheCacheKeeps, _server.Requests);
        Assert.Equal(0, await StillAliveAsync(early));
    }
}
