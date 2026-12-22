using System.Net.Sockets;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PoolExecutionTests;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;
using static KingbaseConnector.ProtocolTests.PgSessionResetTests;

namespace KingbaseConnector.ProtocolTests;

[CollectionDefinition(nameof(GlobalPoolRegistryCollection), DisableParallelization = true)]
public sealed class GlobalPoolRegistryCollection { }

// ClearAllPools also clears private pools owned by other test classes; these run after the parallel suite.
[Collection(nameof(GlobalPoolRegistryCollection))]
public sealed class GlobalPoolClearTests
{
    [Fact]
    public async Task ChangeDatabaseReturnsTheOriginalLeaseToItsOriginalPool()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var configuration = Configuration(listener).ConnectionString;
        var otherBaseline = Baseline(); otherBaseline[0] = "other";
        var peer = Task.Run(async () =>
        {
            using var original = await listener.AcceptTcpClientAsync(guard.Token);
            using var originalStream = original.GetStream(); await InitializePool(originalStream, guard.Token);
            await Reset(originalStream, guard.Token);
            using var other = await listener.AcceptTcpClientAsync(guard.Token);
            using var otherStream = other.GetStream();
            Assert.Contains("database\0other\0", Encoding.UTF8.GetString(await ReadStartupAsync(otherStream, guard.Token)));
            await InitializePool(otherStream, guard.Token, otherBaseline, readStartup: false);
            await Ping(originalStream, guard.Token); await Query(originalStream, "SELECT original", 12002, guard.Token);
            await Reset(originalStream, guard.Token); await Reset(otherStream, guard.Token, baseline: otherBaseline);
            Assert.Equal(0, await originalStream.ReadAsync(new byte[1], guard.Token));
            Assert.Equal(0, await otherStream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(configuration); await connection.OpenAsync(guard.Token);
        connection.ChangeDatabase("other"); Assert.Equal("other", connection.Database);
        using var sameDatabase = new KingbaseConnection(configuration); await sameDatabase.OpenAsync(guard.Token);
        using (var command = new KingbaseCommand("SELECT original", sameDatabase)) Assert.Equal(7, await command.ExecuteScalarAsync(guard.Token));
        await sameDatabase.CloseAsync(); await connection.CloseAsync(); KingbaseConnection.ClearAllPools();
        await peer.WaitAsync(guard.Token); Assert.False(listener.Pending());
    }

    [Fact]
    public async Task ClearAllClosesPrivateIdlePoolsAndRetiresDirectActiveLeasesOnlyOnReturn()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var configuration = Configuration(listener).ConnectionString;
        using var source = new KingbaseDataSourceBuilder(configuration).Build();
        var peer = Task.Run(async () =>
        {
            using var direct = await listener.AcceptTcpClientAsync(guard.Token);
            using var directStream = direct.GetStream(); await InitializePool(directStream, guard.Token);
            using var owned = await listener.AcceptTcpClientAsync(guard.Token);
            using var ownedStream = owned.GetStream(); await InitializePool(ownedStream, guard.Token);
            var active = Task.Run(async () =>
            { await Query(directStream, "SELECT active-after-clear", uint.MaxValue, guard.Token); Assert.Equal(0, await directStream.ReadAsync(new byte[1], guard.Token)); }, guard.Token);
            await Reset(ownedStream, guard.Token); Assert.Equal(0, await ownedStream.ReadAsync(new byte[1], guard.Token));
            await active.WaitAsync(guard.Token);
        }, guard.Token);
        using var directConnection = new KingbaseConnection(configuration); await directConnection.OpenAsync(guard.Token);
        using var privateConnection = await source.OpenConnectionAsync(guard.Token); await privateConnection.CloseAsync();
        KingbaseConnection.ClearAllPools();
        using (var query = new KingbaseCommand("SELECT active-after-clear", directConnection)) Assert.Equal(7, await query.ExecuteScalarAsync(guard.Token));
        await directConnection.CloseAsync(); await peer.WaitAsync(guard.Token);
    }
}
