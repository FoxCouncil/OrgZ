// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OrgZ.Tests;

/// <summary>
/// A web server on this computer only, for tests of playback from an address. It gives one
/// file at /file, with byte ranges, and a chain of redirects in front of it (/hop/3 goes to
/// /hop/2 ... to /file). It keeps what was asked of it, and it can break a connection in the
/// middle of the file once, as a network does.
/// </summary>
internal sealed class LoopbackMediaSite : IDisposable
{
    public sealed record Request(string Path, string? Range, string? UserAgent);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly byte[] _file;
    private readonly string _contentType;
    private readonly object _gate = new();
    private readonly List<Request> _requests = [];
    private volatile bool _stopped;
    private int _breakAfterBytes;

    public int Port { get; }

    /// <summary>False for a server that cannot give a part of the file: every answer is the whole file.</summary>
    public bool Ranges { get; set; } = true;

    public LoopbackMediaSite(byte[] file, string contentType)
    {
        _file = file;
        _contentType = contentType;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(Accept) { IsBackground = true, Name = "TestMediaSite" }.Start();
    }

    public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

    /// <summary>The next answer that has more than this many bytes stops there, and the connection is reset. Once.</summary>
    public void BreakNextAnswerAfter(int bytes) => Volatile.Write(ref _breakAfterBytes, bytes);

    public List<Request> Requests()
    {
        lock (_gate)
        {
            return [.. _requests];
        }
    }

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

            new Thread(() => Serve(client)) { IsBackground = true, Name = "TestMediaSiteConnection" }.Start();
        }
    }

    private void Serve(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);

                while (true)
                {
                    var requestLine = reader.ReadLine();
                    if (string.IsNullOrEmpty(requestLine))
                    {
                        return;
                    }

                    string? range = null;
                    string? userAgent = null;
                    string? line;
                    while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                    {
                        if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                        {
                            range = line["Range:".Length..].Trim();
                        }
                        else if (line.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase))
                        {
                            userAgent = line["User-Agent:".Length..].Trim();
                        }
                    }

                    var path = requestLine.Split(' ')[1];
                    lock (_gate)
                    {
                        _requests.Add(new Request(path, range, userAgent));
                    }

                    if (path.StartsWith("/hop/", StringComparison.Ordinal))
                    {
                        var left = int.Parse(path["/hop/".Length..]);
                        var next = left <= 1 ? "/file" : $"/hop/{left - 1}";
                        Send(stream, $"HTTP/1.1 302 Found\r\nLocation: {Url(next)}\r\nContent-Length: 0\r\nConnection: keep-alive\r\n\r\n", []);
                        continue;
                    }

                    if (path != "/file")
                    {
                        Send(stream, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", []);
                        return;
                    }

                    long from = 0;
                    long to = _file.Length - 1;
                    if (!Ranges)
                    {
                        range = null;
                    }

                    if (range is not null && range.StartsWith("bytes=", StringComparison.Ordinal))
                    {
                        var parts = range["bytes=".Length..].Split('-');
                        from = long.Parse(parts[0]);
                        if (parts.Length > 1 && parts[1].Length > 0)
                        {
                            to = Math.Min(to, long.Parse(parts[1]));
                        }
                    }

                    var body = _file.AsSpan((int)from, (int)(to - from + 1)).ToArray();
                    var head = range is null
                        ? $"HTTP/1.1 200 OK\r\nContent-Type: {_contentType}\r\n{(Ranges ? "Accept-Ranges: bytes\r\n" : "")}Content-Length: {body.Length}\r\nConnection: keep-alive\r\n\r\n"
                        : $"HTTP/1.1 206 Partial Content\r\nContent-Type: {_contentType}\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {from}-{to}/{_file.Length}\r\nContent-Length: {body.Length}\r\nConnection: keep-alive\r\n\r\n";

                    var limit = Volatile.Read(ref _breakAfterBytes);
                    if (limit > 0 && body.Length > limit && Interlocked.CompareExchange(ref _breakAfterBytes, 0, limit) == limit)
                    {
                        // The whole length was promised and a part is given, and the connection
                        // is reset: what a player sees when a network path goes away.
                        Send(stream, head, body[..limit]);
                        client.Client.LingerState = new LingerOption(true, 0);
                        return;
                    }

                    Send(stream, head, body);
                }
            }
        }
        catch (Exception)
        {
            // The player closed the connection: a stop, a seek, or the end.
        }
    }

    private static void Send(NetworkStream stream, string head, byte[] body)
    {
        stream.Write(Encoding.ASCII.GetBytes(head));
        stream.Write(body);
        stream.Flush();
    }

    public void Dispose()
    {
        _stopped = true;
        _listener.Stop();
    }
}
