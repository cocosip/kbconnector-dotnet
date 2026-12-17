using System.Net.Sockets;

namespace KingbaseConnector.Protocol;

/// <summary>Opens native MySQL wire sessions from the connection string with endpoint fallthrough and a deadline.</summary>
internal static class PgMySqlConnector
{
    internal static async Task<PgMySqlSession> OpenAsync(string connectionString, CancellationToken cancellationToken = default,
        KingbasePasswordProvider? passwordProvider = null)
    {
        var settings = new KingbaseConnectionStringBuilder(connectionString);
        settings.Validate();
        if (settings.WireProtocol != KingbaseWireProtocol.MySql)
            throw new ArgumentException("The native MySQL connector requires Wire Protocol=MySql.", nameof(connectionString));
        PgPasswordProvider.Validate(settings, passwordProvider);
        var password = passwordProvider is null
            ? settings.Password
            : await PgPasswordProvider.GetAsync(passwordProvider, settings, cancellationToken).ConfigureAwait(false);
        var endpoints = settings.Endpoints();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (settings.Timeout > 0) deadline.CancelAfter(checked(settings.Timeout * 1000));
        Exception? lastError = null;
        foreach (var endpoint in endpoints)
        {
            if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
            TcpClient? client = null;
            try
            {
                client = new TcpClient { NoDelay = true };
                if (settings.TcpKeepalive)
                    client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                using (deadline.Token.Register(() => { try { client.Close(); } catch { } }))
                {
#if NET8_0_OR_GREATER
                    await client.ConnectAsync(endpoint.Host, endpoint.Port, deadline.Token).ConfigureAwait(false);
#else
                    await client.ConnectAsync(endpoint.Host, endpoint.Port).ConfigureAwait(false);
#endif
                }
                var stream = client.GetStream();
                var isKeepAliveEnabled = client.Client.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive) is int keepAlive && keepAlive != 0;
                var session = await PgMySqlSession.OpenAsync(stream, settings.Username, settings.Database, password,
                    ownsStream: true, deadline.Token, settings.SslMode, endpoint.Host, settings.RootCertificate, isKeepAliveEnabled).ConfigureAwait(false);
                client = null;
                return session;
            }
            catch (Exception error) when (error is SocketException or IOException or TimeoutException or
                System.Security.Authentication.AuthenticationException or NotSupportedException)
            {
                try { client?.Dispose(); } catch { }
                lastError = error;
                if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                if (deadline.IsCancellationRequested) throw new TimeoutException("MySQL connection timed out.", error);
            }
        }
        throw lastError ?? new IOException("No MySQL endpoint was available.");
    }
}
