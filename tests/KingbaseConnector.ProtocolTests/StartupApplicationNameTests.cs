using System.Net.Sockets;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

public sealed class StartupApplicationNameTests
{
    [Fact]
    public async Task LongNonAsciiApplicationNameReachesTheServerClipped()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var settings = Settings(listener);
        settings.ApplicationName = new string('数', 30);
        using var connection = new KingbaseConnection(settings.ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token); using var stream = socket.GetStream();
            var startup = Encoding.UTF8.GetString(await ReadStartupAsync(stream, guard.Token));
            Assert.Contains("application_name\0" + new string('数', 21) + "\0", startup);
            Assert.DoesNotContain(new string('数', 22), startup);
            await Initialize(stream, guard.Token, readStartup: false);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        connection.Close(); await peer.WaitAsync(guard.Token);
    }
}
