// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OrgZ.PlaybackLab;

/// <summary>
/// A web server on this computer only, for the podcast path: it gives one file, with byte
/// ranges, and a chain of redirects in front of it (/hop/3 goes to /hop/2 ... to /file).
/// It keeps what was asked of it, so the lab can say how an engine fetched the file.
/// </summary>
internal sealed class LoopbackSite : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly byte[] _file;
    private readonly string _contentType;
    private readonly object _gate = new();
    private readonly List<string> _requests = [];
    private volatile bool _stopped;

    public int Port { get; }

    public LoopbackSite(byte[] file, string contentType)
    {
        _file = file;
        _contentType = contentType;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(Accept) { IsBackground = true, Name = "LabSite" }.Start();
    }

    public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

    /// <summary>The requests since the last call, each as "path" or "path [range]".</summary>
    public List<string> TakeRequests()
    {
        lock (_gate)
        {
            var taken = _requests.ToList();
            _requests.Clear();
            return taken;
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

            new Thread(() => Serve(client)) { IsBackground = true }.Start();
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
                    string? line;
                    while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                    {
                        if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                        {
                            range = line["Range:".Length..].Trim();
                        }
                    }

                    var path = requestLine.Split(' ')[1];
                    lock (_gate)
                    {
                        _requests.Add(range is null ? path : $"{path} [{range}]");
                    }

                    if (path.StartsWith("/hop/", StringComparison.Ordinal))
                    {
                        var left = int.Parse(path["/hop/".Length..]);
                        var next = left <= 1 ? "/file" : $"/hop/{left - 1}";
                        Send(stream, $"HTTP/1.1 302 Found\r\nLocation: {Url(next)}\r\nContent-Length: 0\r\nConnection: keep-alive\r\n\r\n", []);
                        continue;
                    }

                    long from = 0;
                    long to = _file.Length - 1;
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
                        ? $"HTTP/1.1 200 OK\r\nContent-Type: {_contentType}\r\nAccept-Ranges: bytes\r\nContent-Length: {body.Length}\r\nConnection: keep-alive\r\n\r\n"
                        : $"HTTP/1.1 206 Partial Content\r\nContent-Type: {_contentType}\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {from}-{to}/{_file.Length}\r\nContent-Length: {body.Length}\r\nConnection: keep-alive\r\n\r\n";
                    Send(stream, head, body);
                }
            }
        }
        catch (Exception)
        {
            // The engine closed the connection: a stop, a seek, or the end.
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
