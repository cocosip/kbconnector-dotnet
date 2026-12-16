using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
#if NET8_0_OR_GREATER
using System.Security.Cryptography.X509Certificates;
#endif

namespace KingbaseConnector.Protocol;

/// <summary>Owns one TCP or Unix-domain stream, optionally upgraded with PG SSLRequest and platform TLS.</summary>
internal sealed class PgTransport : IDisposable
{
    readonly TcpClient? _client;
    readonly Socket _socket;
    readonly Stream _stream;
    readonly PgCertificateTrust? _trust;
    int _disposed;

    PgTransport(TcpClient client, Stream stream, PgCertificateTrust? trust)
    {
        _client = client; _socket = client.Client; _stream = stream; _trust = trust;
    }

    PgTransport(Socket socket, Stream stream) { _socket = socket; _stream = stream; }

    internal Stream Stream => Volatile.Read(ref _disposed) == 0 ? _stream : throw new ObjectDisposedException(nameof(PgTransport));

    /// <summary>True when SO_KEEPALIVE is enabled on the socket this transport owns.</summary>
    internal bool IsKeepAliveEnabled => _socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive) is int enabled && enabled != 0;

    internal static bool IsUnixSocketHost(string host) =>
        host.Length != 0 && (host[0] == '/' ||
            (host.Length >= 3 && char.IsLetter(host[0]) && host[1] == ':' && host[2] is '\\' or '/'));

    internal static string ResolveUnixSocketPath(string host, int port)
    {
        var suffix = port.ToString(CultureInfo.InvariantCulture);
        var kingbase = Path.Combine(host, ".s.KINGBASE." + suffix);
        if (File.Exists(kingbase)) return kingbase;
        var postgres = Path.Combine(host, ".s.PGSQL." + suffix);
        return File.Exists(postgres) ? postgres : kingbase;
    }

    internal static PgTransport Connect(string host, int port, KingbaseSslMode sslMode,
        CancellationToken cancellationToken = default, string rootCertificate = "", bool keepalive = false) =>
        ConnectAsync(host, port, sslMode, cancellationToken, rootCertificate, keepalive).GetAwaiter().GetResult();

    internal static async Task<PgTransport> ConnectAsync(string host, int port, KingbaseSslMode sslMode,
        CancellationToken cancellationToken = default, string rootCertificate = "", bool keepalive = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(host) || host.IndexOf('\0') >= 0)
            throw new ArgumentException("A valid host is required.", nameof(host));
        if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (sslMode != KingbaseSslMode.Disable && sslMode != KingbaseSslMode.Require && sslMode != KingbaseSslMode.VerifyFull)
            throw new ArgumentOutOfRangeException(nameof(sslMode));
        if (rootCertificate.Length != 0 && sslMode != KingbaseSslMode.VerifyFull)
            throw new ArgumentException("Root Certificate requires SSL Mode=VerifyFull.");

        if (IsUnixSocketHost(host))
        {
            if (sslMode != KingbaseSslMode.Disable)
                throw new NotSupportedException("TLS is not used on a Unix domain socket; set SSL Mode=Disable.");
#if NETSTANDARD2_0
            throw new PlatformNotSupportedException("Unix domain sockets require .NET Standard 2.1 or later.");
#else
            var path = ResolveUnixSocketPath(host, port);
            var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            Stream? unixStream = null;
            try
            {
                using (cancellationToken.Register(() => Abort(unix)))
                {
#if NET8_0_OR_GREATER
                    await unix.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellationToken).ConfigureAwait(false);
#else
                    await unix.ConnectAsync(new UnixDomainSocketEndPoint(path)).ConfigureAwait(false);
#endif
                    unixStream = new NetworkStream(unix, ownsSocket: true);
                }
                cancellationToken.ThrowIfCancellationRequested();
                return new PgTransport(unix, unixStream);
            }
            catch
            {
                try { unixStream?.Dispose(); } catch { }
                Abort(unix);
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
#endif
        }

        var client = new TcpClient { NoDelay = true };
        Stream? connectedStream = null;
        PgCertificateTrust? certificateTrust = null;
        try
        {
            if (rootCertificate.Length != 0) certificateTrust = await PgCertificateTrust.LoadAsync(rootCertificate, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            using (cancellationToken.Register(() => Abort(client)))
            {
#if NET8_0_OR_GREATER
                await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
#else
                await client.ConnectAsync(host, port).ConfigureAwait(false);
#endif
                if (keepalive) client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                connectedStream = client.GetStream();
                if (sslMode != KingbaseSslMode.Disable)
                {
                    var request = PgFrontendMessages.SslRequest();
                    await connectedStream.WriteAsync(request, 0, request.Length, cancellationToken).ConfigureAwait(false);
                    var reply = new byte[1];
                    if (await connectedStream.ReadAsync(reply, 0, 1, cancellationToken).ConfigureAwait(false) != 1)
                        throw new EndOfStreamException("The PG transport ended before its SSL reply.");
                    if (reply[0] != (byte)'S') throw new IOException("The PG endpoint did not accept TLS.");

                    var ssl = sslMode == KingbaseSslMode.Require
                        ? new SslStream(connectedStream, false, (_, _, _, _) => true)
                        : certificateTrust is not null ? new SslStream(connectedStream, false, certificateTrust.Validate)
                        : new SslStream(connectedStream, false);
                    connectedStream = ssl;
#if NET8_0_OR_GREATER
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = host,
                        EnabledSslProtocols = SslProtocols.None,
                        CertificateChainPolicy = certificateTrust?.CreatePolicy(),
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    }, cancellationToken).ConfigureAwait(false);
#else
                    await ssl.AuthenticateAsClientAsync(host, null, SslProtocols.None, false).ConfigureAwait(false);
#endif
                    if (!ssl.IsEncrypted || !ssl.IsSigned) throw new IOException("The PG TLS stream is not protected.");
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new PgTransport(client, connectedStream, certificateTrust);
        }
        catch
        {
            try { connectedStream?.Dispose(); } catch { }
            Abort(client);
            certificateTrust?.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    static void Abort(TcpClient client)
    {
        try { client.Dispose(); } catch { }
    }

    static void Abort(Socket socket)
    {
        try { socket.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stream.Dispose(); }
        finally
        {
            try { if (_client is not null) _client.Dispose(); else _socket.Dispose(); }
            finally { _trust?.Dispose(); }
        }
    }
}
