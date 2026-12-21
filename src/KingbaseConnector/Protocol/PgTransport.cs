using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace KingbaseConnector.Protocol;

/// <summary>Owns one TCP or Unix-domain stream, optionally upgraded with PG SSLRequest and platform TLS.</summary>
internal sealed class PgTransport : IDisposable
{
    readonly TcpClient? _client;
    readonly Socket _socket;
    readonly Stream _stream;
    readonly PgCertificateTrust? _trust;
    readonly X509Certificate2? _clientCertificate;
    readonly byte[]? _channelBinding;
    int _disposed;

    PgTransport(TcpClient client, Stream stream, PgCertificateTrust? trust, X509Certificate2? clientCertificate, byte[]? channelBinding)
    {
        _client = client; _socket = client.Client; _stream = stream; _trust = trust; _clientCertificate = clientCertificate;
        _channelBinding = channelBinding;
    }

    PgTransport(Socket socket, Stream stream) { _socket = socket; _stream = stream; }

    internal Stream Stream => Volatile.Read(ref _disposed) == 0 ? _stream : throw new ObjectDisposedException(nameof(PgTransport));
    /// <summary>RFC 5929 tls-server-end-point hashes for SCRAM channel binding; null without TLS.</summary>
    internal byte[]? ChannelBindingToken => _channelBinding;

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
        CancellationToken cancellationToken = default, string rootCertificate = "", bool keepalive = false,
        string clientCertificate = "", string clientCertificatePassword = "", string clientKey = "") =>
        ConnectAsync(host, port, sslMode, cancellationToken, rootCertificate, keepalive, clientCertificate,
            clientCertificatePassword, clientKey).GetAwaiter().GetResult();

    internal static async Task<PgTransport> ConnectAsync(string host, int port, KingbaseSslMode sslMode,
        CancellationToken cancellationToken = default, string rootCertificate = "", bool keepalive = false,
        string clientCertificate = "", string clientCertificatePassword = "", string clientKey = "")
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(host) || host.IndexOf('\0') >= 0)
            throw new ArgumentException("A valid host is required.", nameof(host));
        if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (sslMode != KingbaseSslMode.Disable && sslMode != KingbaseSslMode.Require && sslMode != KingbaseSslMode.VerifyFull)
            throw new ArgumentOutOfRangeException(nameof(sslMode));
        if (rootCertificate.Length != 0 && sslMode != KingbaseSslMode.VerifyFull)
            throw new ArgumentException("Root Certificate requires SSL Mode=VerifyFull.");
        if (clientCertificate.Length != 0 && sslMode == KingbaseSslMode.Disable)
            throw new ArgumentException("A client certificate requires TLS.");
        if (clientCertificatePassword.Length != 0 && clientCertificate.Length == 0)
            throw new ArgumentException("Client Certificate Password requires Client Certificate.");
        if (clientKey.Length != 0 && clientCertificate.Length == 0)
            throw new ArgumentException("Client Key requires Client Certificate.");

        if (IsUnixSocketHost(host))
        {
            if (sslMode != KingbaseSslMode.Disable)
                throw new NotSupportedException("TLS is not used on a Unix domain socket; set SSL Mode=Disable.");
            var path = ResolveUnixSocketPath(host, port);
            var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            Stream? unixStream = null;
            try
            {
                using (cancellationToken.Register(() => Abort(unix)))
                {
                    var endpoint = PgUnixEndpoint.Create(path);
#if NET8_0_OR_GREATER
                    await unix.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
#else
                    await unix.ConnectAsync(endpoint).ConfigureAwait(false);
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
        }

        var client = new TcpClient { NoDelay = true };
        Stream? connectedStream = null;
        PgCertificateTrust? certificateTrust = null;
        X509Certificate2? clientCertificateValue = null;
        byte[]? channelBinding = null;
        try
        {
            if (rootCertificate.Length != 0) certificateTrust = await PgCertificateTrust.LoadAsync(rootCertificate, cancellationToken).ConfigureAwait(false);
            if (clientCertificate.Length != 0)
                clientCertificateValue = await LoadClientCertificateAsync(clientCertificate, clientCertificatePassword, clientKey, cancellationToken).ConfigureAwait(false);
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
                    var clientCertificates = clientCertificateValue is null ? null : new X509CertificateCollection { clientCertificateValue };
#if NET8_0_OR_GREATER
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = host,
                        EnabledSslProtocols = SslProtocols.None,
                        CertificateChainPolicy = certificateTrust?.CreatePolicy(),
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        ClientCertificates = clientCertificates
                    }, cancellationToken).ConfigureAwait(false);
#else
                    await ssl.AuthenticateAsClientAsync(host, clientCertificates, SslProtocols.None, false).ConfigureAwait(false);
#endif
                    if (!ssl.IsEncrypted || !ssl.IsSigned) throw new IOException("The PG TLS stream is not protected.");
                    channelBinding = CreateChannelBinding(ssl.RemoteCertificate);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new PgTransport(client, connectedStream, certificateTrust, clientCertificateValue, channelBinding);
        }
        catch
        {
            try { connectedStream?.Dispose(); } catch { }
            Abort(client);
            certificateTrust?.Dispose();
            clientCertificateValue?.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    static byte[] CreateChannelBinding(X509Certificate? certificate)
    {
        if (certificate is null) throw new IOException("The PG TLS server certificate is unavailable for channel binding.");
        var raw = certificate.GetRawCertData();
        var algorithm = certificate is X509Certificate2 modern ? modern.SignatureAlgorithm?.Value : null;
        using HashAlgorithm hash = algorithm switch
        {
            "1.2.840.113549.1.1.12" or "1.2.840.10045.4.3.3" => SHA384.Create(),
            "1.2.840.113549.1.1.13" or "1.2.840.10045.4.3.4" => SHA512.Create(),
            _ => SHA256.Create()
        };
        return hash.ComputeHash(raw);
    }

    static async Task<X509Certificate2> LoadClientCertificateAsync(string path, string password, string keyPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        X509Certificate2? certificate = null;
        try
        {
            if (path.IndexOf('\0') >= 0) throw new FormatException();
            var data = await ReadBoundedAsync(path, token).ConfigureAwait(false);
            try
            {
                if (data[0] == 0x30) certificate = LoadPkcs12(data, password);
                else
                {
#if NET8_0_OR_GREATER
                    var certText = new System.Text.UTF8Encoding(false, true).GetString(data);
                    var combined = keyPath.Length == 0;
                    var keyData = combined ? data : await ReadBoundedAsync(keyPath, token).ConfigureAwait(false);
                    try
                    {
                        var keyText = new System.Text.UTF8Encoding(false, true).GetString(keyData);
                        if (!certText.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal) ||
                            !keyText.Contains("-----BEGIN", StringComparison.Ordinal)) throw new FormatException();
                        var encrypted = certText.Contains("ENCRYPTED PRIVATE KEY", StringComparison.Ordinal) ||
                            keyText.Contains("ENCRYPTED PRIVATE KEY", StringComparison.Ordinal);
                        var pemCertificate = combined
                            ? (encrypted ? X509Certificate2.CreateFromEncryptedPemFile(path, password)
                                : X509Certificate2.CreateFromPemFile(path))
                            : (encrypted ? X509Certificate2.CreateFromEncryptedPem(certText, keyText, password)
                                : X509Certificate2.CreateFromPem(certText, keyText));
                        try
                        {
                            var pkcs12 = pemCertificate.Export(X509ContentType.Pfx, (string?)null);
                            try { certificate = LoadPkcs12(pkcs12, ""); }
                            finally { Array.Clear(pkcs12, 0, pkcs12.Length); }
                        }
                        finally { pemCertificate.Dispose(); }
                    }
                    finally { Array.Clear(keyData, 0, keyData.Length); }
#else
                    throw new FormatException();
#endif
                }
                if (!certificate.HasPrivateKey) throw new FormatException();
                return certificate;
            }
            finally { Array.Clear(data, 0, data.Length); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { certificate?.Dispose(); throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException or System.Security.Cryptography.CryptographicException or FormatException)
        {
            certificate?.Dispose();
            token.ThrowIfCancellationRequested();
            throw new AuthenticationException("The configured client certificate file is invalid or unavailable.");
        }
        catch { certificate?.Dispose(); throw; }
    }

    static async Task<byte[]> ReadBoundedAsync(string path, CancellationToken token)
    {
        if (path.IndexOf('\0') >= 0) throw new FormatException();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length <= 0 || file.Length > 1048576) throw new FormatException();
        var data = new byte[(int)file.Length + 1];
        var count = 0;
        while (count < data.Length)
        {
            var read = await file.ReadAsync(data, count, data.Length - count, token).ConfigureAwait(false);
            if (read == 0) break;
            count += read;
        }
        token.ThrowIfCancellationRequested();
        if (count == 0 || count == data.Length) throw new FormatException();
        Array.Resize(ref data, count);
        return data;
    }

    static X509Certificate2 LoadPkcs12(byte[] data, string password)
    {
        var secret = password.Length == 0 ? null : password;
#if NETSTANDARD2_0
        return new X509Certificate2(data, secret);
#else
        // Windows Schannel cannot use an ephemeral client credential; other platforms keep the key ephemeral.
        var flags = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)
            ? X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable
            : X509KeyStorageFlags.EphemeralKeySet;
#if NET9_0_OR_GREATER
        return X509CertificateLoader.LoadPkcs12(data, secret, flags);
#else
        return new X509Certificate2(data, secret, flags);
#endif
#endif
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
            finally { _trust?.Dispose(); _clientCertificate?.Dispose(); }
        }
    }
}
