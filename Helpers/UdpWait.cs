// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Net.Sockets;

namespace OrgZ.Helpers;

/// <summary>
/// The wait that goes before a blocking UDP receive on a dedicated thread.
///
/// A thread that sits in a blocking receive holds the socket handle for as long as the call
/// lasts. On macOS nothing ends that call for a UDP socket: Socket.Dispose on another thread
/// then waits for the handle and never returns. The wait here holds the handle for one short
/// slice at a time, so a close on another thread completes within one slice on every platform.
/// </summary>
internal static class UdpWait
{
    /// <summary>The longest time a close on another thread can wait for this thread.</summary>
    public const int SliceMilliseconds = 100;

    /// <summary>
    /// Blocks until a datagram can be read. Returns false when the token is cancelled or the
    /// socket is closed; the caller then stops, it does not receive.
    /// </summary>
    public static bool ForDatagram(Socket socket, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (socket.Poll(SliceMilliseconds * 1000, SelectMode.SelectRead))
                {
                    // Linux reports a socket that is being closed as readable. A cancel that
                    // came first means "stop", whatever the socket says.
                    return !token.IsCancellationRequested;
                }
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (SocketException ex) when (token.IsCancellationRequested || ex.SocketErrorCode is SocketError.Interrupted or SocketError.OperationAborted)
            {
                // Windows ends the wait at once when the socket is closed on another thread.
                return false;
            }
        }

        return false;
    }
}
