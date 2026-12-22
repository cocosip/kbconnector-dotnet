using System.Net;
using System.Net.Sockets;

namespace KingbaseConnector.ProtocolTests;

/// <summary>
/// Loopback-only listener that returns test clients which abort after peer EOF.
/// Closing with RST after the client's FIN clears the client-side TIME_WAIT state, so thousands of
/// short-lived protocol tests do not exhaust the Windows ephemeral port range.
/// </summary>
internal sealed class LoopbackListener : IDisposable
{
    readonly TcpListener _listener;

    internal LoopbackListener(bool ipv6 = false)
    {
        var address = ipv6 && Socket.OSSupportsIPv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        _listener = new TcpListener(address, 0);
        _listener.Start();
    }

    internal EndPoint LocalEndpoint => _listener.LocalEndpoint;
    internal bool Pending() => _listener.Pending();
    internal void Stop() => _listener.Stop();
    internal Task<LoopbackClient> AcceptTcpClientAsync(CancellationToken token) => AcceptAsync(token);
    internal Task<LoopbackClient> AcceptTcpClientAsync() => AcceptAsync(CancellationToken.None);

    async Task<LoopbackClient> AcceptAsync(CancellationToken token) =>
        new(await _listener.AcceptSocketAsync(token).ConfigureAwait(false));

    public void Dispose() => _listener.Dispose();
}

internal sealed class LoopbackClient : IDisposable
{
    readonly Socket _socket;
    readonly NetworkStream _stream;

    internal LoopbackClient(Socket socket)
    {
        _socket = socket;
        // The socket is owned here so Dispose can inspect peer EOF and choose FIN versus RST before closing.
        _stream = new NetworkStream(socket, ownsSocket: false);
    }

    internal Socket Client => _socket;
    internal NetworkStream GetStream() => _stream;
    internal void Close() => Dispose();

    public void Dispose()
    {
        try
        {
            // EOF already means the client closed first (the normal test epilogue). Abort instead of sending
            // our own FIN so its kernel drops the client-side TIME_WAIT instead of holding the ephemeral port.
            if (!_socket.SafeHandle.IsClosed && _socket.Poll(0, SelectMode.SelectRead) && _socket.Available == 0)
                _socket.LingerState = new LingerOption(true, 0);
        }
        catch { }
        _stream.Dispose();
        _socket.Dispose();
    }
}
