using System.Net;
using System.Net.Sockets;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

public sealed class TransportKeepaliveTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TcpKeepaliveKeywordControlsTheSocketOption(bool enabled)
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            await Task.Delay(100, guard.Token);
        }, guard.Token);
        using var transport = await PgTransport.ConnectAsync("127.0.0.1", port, KingbaseSslMode.Disable, guard.Token, "", enabled);
        Assert.Equal(enabled, transport.IsKeepAliveEnabled);
        Assert.Equal(enabled, new KingbaseConnectionStringBuilder(
            "Host=127.0.0.1;Port=1;Database=db;Username=user;Tcp Keepalive=" + (enabled ? "true" : "false")).TcpKeepalive);
        await accepted;
    }
}
