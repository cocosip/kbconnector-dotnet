using System.Data;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;
using static KingbaseConnector.ProtocolTests.PgSessionResetTests;

namespace KingbaseConnector.ProtocolTests;

public sealed partial class PoolExecutionTests
{
    [Fact]
    public async Task TwentyConcurrentBorrowersShareExactlyTwoPhysicalSessions()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var settings = Configuration(listener); settings.MaxPoolSize = 2;
        using var source = new KingbaseDataSourceBuilder(settings.ConnectionString).Build();
        var opened = 0; var queries = 0;
        var bothOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = client.GetStream(); await InitializePool(stream, guard.Token);
            var first = true; var code = new byte[1];
            while (await stream.ReadAsync(code, guard.Token) != 0)
            {
                if (code[0] == 'Q')
                {
                    // The idle validation query is the only Simple query between borrowers.
                    var rest = new byte[13]; await stream.ReadExactlyAsync(rest, guard.Token);
                    Assert.Equal(Join(Int32(13), Encoding.ASCII.GetBytes("SELECT 1\0")), rest);
                    await stream.WriteAsync(Scalar("1"), guard.Token); continue;
                }
                Assert.Equal((byte)'P', code[0]);
                var frames = await ReadExtended(stream, guard.Token, parseCodeConsumed: true);
                Assert.Equal(Frame('P', Join([0], Encoding.ASCII.GetBytes("SELECT 7\0"), [0, 0])), frames[0]);
                await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, first ? uint.MaxValue : 12002, 4), Row(["7"]), Complete(), Ready()), guard.Token);
                Interlocked.Increment(ref queries); first = false; await Reset(stream, guard.Token);
            }
        }
        var peers = Task.WhenAll(Serve(), Serve());
        var borrowers = Enumerable.Range(0, 20).Select(async _ =>
        {
            using var connection = await source.OpenConnectionAsync(guard.Token);
            if (Interlocked.Increment(ref opened) == 2) bothOpen.TrySetResult();
            await bothOpen.Task.WaitAsync(guard.Token);
            using var command = new KingbaseCommand("SELECT 7", connection);
            Assert.Equal(7, await command.ExecuteScalarAsync(guard.Token)); await connection.CloseAsync();
            Assert.Equal(ConnectionState.Closed, connection.State);
        }).ToArray();
        await Task.WhenAll(borrowers).WaitAsync(guard.Token);
        Assert.Equal(20, queries); Assert.False(listener.Pending()); source.Dispose(); await peers.WaitAsync(guard.Token);
    }
}
