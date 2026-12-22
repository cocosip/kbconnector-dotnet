using System.Net;
using System.Net.Sockets;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>C15: Keep Alive probes a caller-held idle connection with SQL.</summary>
public sealed class IdleKeepAliveTests
{
    static KingbaseConnectionStringBuilder Settings(LoopbackListener listener, int commandTimeout = 5)
    {
        return new KingbaseConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Database = "db",
            Username = "user", Password = "private-password", Pooling = false, KeepAlive = 1,
            CommandTimeout = commandTimeout, SslMode = KingbaseSslMode.Disable
        };
    }

    [Fact]
    public async Task HeldIdleConnectionIsProbedAndStillExecutesCommands()
    {
        using var listener = Listen();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var probed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            Assert.Equal("SELECT 1", await ReadQueryAsync(stream, guard.Token));
            await stream.WriteAsync(Scalar("1"), guard.Token);
            probed.TrySetResult();
            var frames = await ReadExtended(stream, guard.Token);
            Assert.Contains("SELECT 42", Encoding.UTF8.GetString(frames[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Value("42"), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        await connection.OpenAsync(guard.Token);
        await probed.Task.WaitAsync(guard.Token);
        using (var command = new KingbaseCommand("SELECT 42", connection))
            Assert.Equal(42, await command.ExecuteScalarAsync(guard.Token));
        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
        connection.Close();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task BrokenIdleProbeMarksTheHeldConnectionBroken()
    {
        using var listener = Listen();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            Assert.Equal("SELECT 1", await ReadQueryAsync(stream, guard.Token));
            // Closing without a reply turns the idle probe into a broken session.
        }, guard.Token);
        using var connection = new KingbaseConnection(Settings(listener, 2).ConnectionString);
        var broken = new TaskCompletionSource<System.Data.ConnectionState>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.StateChange += (_, change) =>
        {
            if (change.CurrentState == System.Data.ConnectionState.Broken) broken.TrySetResult(change.CurrentState);
        };
        await connection.OpenAsync(guard.Token);
        Assert.Equal(System.Data.ConnectionState.Broken, await broken.Task.WaitAsync(guard.Token));
        Assert.Equal(System.Data.ConnectionState.Broken, connection.State);
        using (var command = new KingbaseCommand("SELECT 1", connection))
            Assert.Throws<InvalidOperationException>(() => command.ExecuteNonQuery());
        await connection.CloseAsync();
        Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
        await peer.WaitAsync(guard.Token);
    }
}
