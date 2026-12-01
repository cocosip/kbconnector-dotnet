using System.Net;
using System.Net.Sockets;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

public sealed class PassfileExecutionTests
{
    [Fact]
    public async Task PassfileSuppliesThePasswordWhenTheConnectionStringHasNone()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var path = WritePassfile($"127.0.0.1:{port}:db:user:file-secret");
        try
        {
            var settings = Settings(listener); settings.Password = ""; settings.Passfile = path;
            using var connection = new KingbaseConnection(settings.ConnectionString);
            var peer = Task.Run(async () =>
            {
                using var socket = await listener.AcceptTcpClientAsync(guard.Token); using var stream = socket.GetStream();
                await ReadStartupAsync(stream, guard.Token);
                await stream.WriteAsync(Frame('R', Int32(3)), guard.Token);
                var response = await CopyExecutionTests.Frontend(stream, guard.Token);
                Assert.Equal('p', response.Code);
                Assert.Equal(Encoding.UTF8.GetBytes("file-secret\0"), response.Payload);
                await Initialize(stream, guard.Token, readStartup: false);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }, guard.Token);
            await connection.OpenAsync(guard.Token);
            connection.Close(); await peer.WaitAsync(guard.Token);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task UnmatchedPassfileEntryReachesTheServerWithoutAPassword()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var path = WritePassfile($"127.0.0.1:{port}:db:other-user:file-secret");
        try
        {
            var settings = Settings(listener); settings.Password = ""; settings.Passfile = path;
            using var connection = new KingbaseConnection(settings.ConnectionString);
            var peer = Task.Run(async () =>
            {
                using var socket = await listener.AcceptTcpClientAsync(guard.Token); using var stream = socket.GetStream();
                await ReadStartupAsync(stream, guard.Token);
                await stream.WriteAsync(Frame('R', Int32(3)), guard.Token);
                var response = await CopyExecutionTests.Frontend(stream, guard.Token);
                Assert.Equal('p', response.Code);
                Assert.Equal(Encoding.UTF8.GetBytes("\0"), response.Payload);
                await Initialize(stream, guard.Token, readStartup: false);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }, guard.Token);
            await connection.OpenAsync(guard.Token);
            connection.Close(); await peer.WaitAsync(guard.Token);
        }
        finally { File.Delete(path); }
    }

    static string WritePassfile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "kbconnector-passfile-" + Guid.NewGuid().ToString("N") + ".conf");
        File.WriteAllText(path, content + "\n");
        // A passfile is private by contract, and the default umask on Unix would make it group readable.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }
}
