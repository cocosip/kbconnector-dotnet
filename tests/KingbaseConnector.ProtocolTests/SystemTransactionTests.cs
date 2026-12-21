using System.Data;
using System.Net.Sockets;
using System.Text;
using System.Transactions;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>X04: an ambient or explicitly enlisted system transaction owns one local Kingbase transaction.</summary>
public sealed class SystemTransactionTests
{
    static byte[] Result(string tag, char status) => Join(Frame('1'), Frame('2'), Frame('n'),
        Frame('C', Encoding.UTF8.GetBytes(tag + "\0")), Frame('Z', [(byte)status]));

    static async Task Expect(NetworkStream stream, string sql, byte[] response, CancellationToken token)
    {
        var frames = await ReadExtended(stream, token);
        Assert.Equal(Frame('P', Join([0], Encoding.UTF8.GetBytes(sql + "\0"), [0, 0])), frames[0]);
        await stream.WriteAsync(response, token);
    }

    static async Task ExpectSimple(NetworkStream stream, string sql, string tag, char status, CancellationToken token)
    {
        Assert.Equal(sql, await ReadQueryAsync(stream, token));
        await stream.WriteAsync(Join(Frame('C', Encoding.UTF8.GetBytes(tag + "\0")), Frame('Z', [(byte)status])), token);
    }

    static TransactionOptions ReadCommitted => new() { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted };

    static async Task Initialize(NetworkStream stream, CancellationToken token)
    {
        await PublicExecutionTests.Initialize(stream, token);
        await SavepointExecutionTests.Limit(stream, token);
    }

    [Fact]
    public async Task AmbientScopeEnlistsOnOpenAndCommitsOnCompletion()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await Expect(stream, "BEGIN ISOLATION LEVEL READ COMMITTED", Result("BEGIN", 'T'), guard.Token);
            await Expect(stream, "UPDATE t SET x=1", Result("UPDATE 1", 'T'), guard.Token);
            await Expect(stream, "COMMIT", Result("COMMIT", 'I'), guard.Token);
            await Expect(stream, "UPDATE t SET x=1", Result("UPDATE 1", 'T'), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using (var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled))
        {
            await connection.OpenAsync(guard.Token);
            using var command = new KingbaseCommand("UPDATE t SET x=1", connection);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
            scope.Complete();
        }
        Assert.Equal(ConnectionState.Open, connection.State);
        using (var command = new KingbaseCommand("UPDATE t SET x=1", connection))
            Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task AmbientScopeWithoutCompleteRollsBackAndLeavesTheConnectionUsable()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await Expect(stream, "BEGIN ISOLATION LEVEL READ COMMITTED", Result("BEGIN", 'T'), guard.Token);
            await Expect(stream, "UPDATE t SET x=1", Result("UPDATE 1", 'T'), guard.Token);
            await Expect(stream, "ROLLBACK", Result("ROLLBACK", 'I'), guard.Token);
            await Expect(stream, "UPDATE t SET x=1", Result("UPDATE 1", 'T'), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using (var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled))
        {
            await connection.OpenAsync(guard.Token);
            using var command = new KingbaseCommand("UPDATE t SET x=1", connection);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
        }
        Assert.Equal(ConnectionState.Open, connection.State);
        using (var command = new KingbaseCommand("UPDATE t SET x=1", connection))
            Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task ScopeCommitCompletesWorkAfterTheEnlistedConnectionIsClosed()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await Expect(stream, "BEGIN ISOLATION LEVEL READ COMMITTED", Result("BEGIN", 'T'), guard.Token);
            await Expect(stream, "UPDATE t SET x=1", Result("UPDATE 1", 'T'), guard.Token);
            await ExpectSimple(stream, "COMMIT", "COMMIT", 'I', guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using (var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled))
        {
            using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
            await connection.OpenAsync(guard.Token);
            using var command = new KingbaseCommand("UPDATE t SET x=1", connection);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
            scope.Complete();
        }
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task ScopeRollbackRevertsWorkAfterTheEnlistedConnectionIsClosed()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await Expect(stream, "BEGIN ISOLATION LEVEL READ COMMITTED", Result("BEGIN", 'T'), guard.Token);
            await Expect(stream, "UPDATE t SET x=1", Result("UPDATE 1", 'T'), guard.Token);
            await ExpectSimple(stream, "ROLLBACK", "ROLLBACK", 'I', guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using (var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled))
        {
            using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
            await connection.OpenAsync(guard.Token);
            using var command = new KingbaseCommand("UPDATE t SET x=1", connection);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
        }
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task ExplicitEnlistTransactionAttachesAnOpenConnection()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await Expect(stream, "BEGIN ISOLATION LEVEL READ COMMITTED", Result("BEGIN", 'T'), guard.Token);
            await Expect(stream, "UPDATE t SET x=1", Result("UPDATE 1", 'T'), guard.Token);
            await Expect(stream, "COMMIT", Result("COMMIT", 'I'), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using (var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled))
        {
            connection.EnlistTransaction(Transaction.Current);
            connection.EnlistTransaction(Transaction.Current);
            using var command = new KingbaseCommand("UPDATE t SET x=1", connection);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
            scope.Complete();
        }
        Assert.Equal(ConnectionState.Open, connection.State);
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task EnlistFalseSkipsAutomaticEnlistmentButAllowsExplicitEnlistment()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var settings = Settings(listener); settings.Enlist = false;
        using var connection = new KingbaseConnection(settings.ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await PublicExecutionTests.Initialize(stream, guard.Token);
            await Expect(stream, "UPDATE t SET x=1", Result("UPDATE 1", 'I'), guard.Token);
            await SavepointExecutionTests.Limit(stream, guard.Token);
            await Expect(stream, "BEGIN ISOLATION LEVEL READ COMMITTED", Result("BEGIN", 'T'), guard.Token);
            await Expect(stream, "UPDATE t SET x=2", Result("UPDATE 1", 'T'), guard.Token);
            await Expect(stream, "COMMIT", Result("COMMIT", 'I'), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using (var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled))
        {
            await connection.OpenAsync(guard.Token);
            using (var command = new KingbaseCommand("UPDATE t SET x=1", connection))
                Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
            connection.EnlistTransaction(Transaction.Current);
            using (var command = new KingbaseCommand("UPDATE t SET x=2", connection))
                Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
            scope.Complete();
        }
        Assert.Equal(ConnectionState.Open, connection.State);
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task ReopeningAClosedEnlistedConnectionReusesItsPendingSession()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await Expect(stream, "BEGIN ISOLATION LEVEL READ COMMITTED", Result("BEGIN", 'T'), guard.Token);
            await Expect(stream, "UPDATE t SET x=1", Result("UPDATE 1", 'T'), guard.Token);
            await Expect(stream, "UPDATE t SET x=2", Result("UPDATE 1", 'T'), guard.Token);
            await Expect(stream, "COMMIT", Result("COMMIT", 'I'), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled);
        var disposed = false;
        try
        {
            using (var first = new KingbaseConnection(Settings(listener).ConnectionString))
            {
                await first.OpenAsync(guard.Token);
                using var command = new KingbaseCommand("UPDATE t SET x=1", first);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
            }
            using (var second = new KingbaseConnection(Settings(listener).ConnectionString))
            {
                await second.OpenAsync(guard.Token);
                using var command = new KingbaseCommand("UPDATE t SET x=2", second);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
                scope.Complete();
                scope.Dispose();
                disposed = true;
            }
        }
        finally { if (!disposed) scope.Dispose(); }
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task PooledReopenInsideScopeReusesThePendingLeaseWithOnePoolSlot()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var settings = PoolExecutionTests.Configuration(listener);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await PoolExecutionTests.InitializePool(stream, guard.Token);
            await SavepointExecutionTests.Limit(stream, guard.Token);
            await Expect(stream, "BEGIN ISOLATION LEVEL READ COMMITTED", Result("BEGIN", 'T'), guard.Token);
            await Expect(stream, "UPDATE t SET x=1", Result("UPDATE 1", 'T'), guard.Token);
            await Expect(stream, "UPDATE t SET x=2", Result("UPDATE 1", 'T'), guard.Token);
            await Expect(stream, "COMMIT", Result("COMMIT", 'I'), guard.Token);
            await PoolExecutionTests.Reset(stream, guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled);
        var disposed = false;
        KingbaseConnection? last = null;
        try
        {
            using (var first = new KingbaseConnection(settings.ConnectionString))
            {
                await first.OpenAsync(guard.Token);
                using var command = new KingbaseCommand("UPDATE t SET x=1", first);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
            }
            using (var second = new KingbaseConnection(settings.ConnectionString))
            {
                last = second;
                await second.OpenAsync(guard.Token);
                using var command = new KingbaseCommand("UPDATE t SET x=2", second);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(guard.Token));
                scope.Complete();
                scope.Dispose();
                disposed = true;
            }
            KingbaseConnection.ClearPool(last);
        }
        finally { if (!disposed) scope.Dispose(); }
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public void ClosedOrLocallyTransactedConnectionsRejectExplicitEnlistment()
    {
        using var transaction = new CommittableTransaction();
        using var connection = new KingbaseConnection("Host=localhost;Database=db;Username=u;Pooling=false");
        Assert.Throws<InvalidOperationException>(() => connection.EnlistTransaction(transaction));
        transaction.Rollback();
    }
}
