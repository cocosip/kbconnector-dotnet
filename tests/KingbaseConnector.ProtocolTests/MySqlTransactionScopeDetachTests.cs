using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Transactions;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E162: closing/reopening a native MySQL connection inside an ambient TransactionScope.</summary>
public sealed class MySqlTransactionScopeDetachTests
{
    static readonly byte[] Seed = Encoding.ASCII.GetBytes("12345678901234567890");
    const uint Caps = PgMySqlHandshake.LongPassword | PgMySqlHandshake.ConnectWithDb |
        PgMySqlHandshake.Protocol41 | PgMySqlHandshake.Transactions |
        PgMySqlHandshake.SecureConnection | PgMySqlHandshake.PluginAuth;

    static byte[] Greeting()
    {
        var b = new List<byte> { 10 };
        b.AddRange(Encoding.ASCII.GetBytes("8.0.0-test\0"));
        b.AddRange(BitConverter.GetBytes(7u));
        b.AddRange(Seed.AsSpan(0, 8).ToArray()); b.Add(0);
        b.Add(unchecked((byte)Caps)); b.Add(unchecked((byte)(Caps >> 8)));
        b.Add(45); b.Add(2); b.Add(0);
        b.Add(unchecked((byte)(Caps >> 16))); b.Add(unchecked((byte)(Caps >> 24)));
        b.Add(21); b.AddRange(new byte[10]);
        b.AddRange(Seed.AsSpan(8).ToArray()); b.Add(0);
        b.AddRange(Encoding.ASCII.GetBytes(PgMySqlHandshake.NativePassword)); b.Add(0);
        return b.ToArray();
    }
    static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer, offset, buffer.Length - offset, token);
            if (read == 0) throw new IOException("peer ended");
            offset += read;
        }
    }
    static async Task<byte[]> ReadPacketAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[4]; await ReadExactAsync(stream, header, token);
        var length = header[0] | (header[1] << 8) | (header[2] << 16);
        var payload = new byte[length]; await ReadExactAsync(stream, payload, token); return payload;
    }
    static async Task WritePacketAsync(Stream stream, int seq, byte[] payload, CancellationToken token)
    {
        var header = new byte[] { (byte)payload.Length, (byte)(payload.Length >> 8), (byte)(payload.Length >> 16), (byte)seq };
        await stream.WriteAsync(header, token); await stream.WriteAsync(payload, token); await stream.FlushAsync(token);
    }
    static async Task ExpectOkAsync(Stream stream, string expected, CancellationToken token)
    {
        var query = await ReadPacketAsync(stream, token);
        Assert.Equal(expected, Encoding.UTF8.GetString(query, 1, query.Length - 1));
        await WritePacketAsync(stream, 1, new byte[] { 0, 0, 0, 0, 0, 0, 0 }, token);
    }
    static string ConnectionString(int port, bool pooling = true) =>
        $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling={pooling};Max Pool Size=1";

    [Fact]
    public async Task CloseBeforeScopeCompleteRollsBackPendingNativeSession()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await WritePacketAsync(stream, 0, Greeting(), guard.Token);
            _ = await ReadPacketAsync(stream, guard.Token);
            await WritePacketAsync(stream, 2, new byte[] { 0, 0, 0, 0, 0, 0, 0 }, guard.Token);
            await ExpectOkAsync(stream, "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE", guard.Token);
            await ExpectOkAsync(stream, "START TRANSACTION", guard.Token);
            await ExpectOkAsync(stream, "UPDATE t SET x=1", guard.Token);
            await ExpectOkAsync(stream, "ROLLBACK", guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using (var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.Serializable },
            TransactionScopeAsyncFlowOption.Enabled))
        {
            using (var connection = new KingbaseConnection(ConnectionString(port, pooling: false)))
            {
                await connection.OpenAsync(guard.Token);
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE t SET x=1";
                await command.ExecuteNonQueryAsync(guard.Token);
                await connection.CloseAsync();
                Assert.Equal(ConnectionState.Closed, connection.State);
            }
        }
        await peer;
    }

    [Fact]
    public async Task ReopenWithinScopeClaimsPendingNativeSessionFromPool()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await WritePacketAsync(stream, 0, Greeting(), guard.Token);
            _ = await ReadPacketAsync(stream, guard.Token);
            await WritePacketAsync(stream, 2, new byte[] { 0, 0, 0, 0, 0, 0, 0 }, guard.Token);
            await ExpectOkAsync(stream, "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE", guard.Token);
            await ExpectOkAsync(stream, "START TRANSACTION", guard.Token);
            await ExpectOkAsync(stream, "UPDATE t SET x=1", guard.Token);
            await ExpectOkAsync(stream, "UPDATE t SET x=2", guard.Token);
            await ExpectOkAsync(stream, "COMMIT", guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        KingbaseConnection? second = null;
        using (var scope = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.Serializable },
            TransactionScopeAsyncFlowOption.Enabled))
        {
            using (var first = new KingbaseConnection(ConnectionString(port)))
            {
                await first.OpenAsync(guard.Token);
                using var command = first.CreateCommand();
                command.CommandText = "UPDATE t SET x=1";
                await command.ExecuteNonQueryAsync(guard.Token);
                await first.CloseAsync();
            }
            second = new KingbaseConnection(ConnectionString(port));
            await second.OpenAsync(guard.Token);
            using (var command = second.CreateCommand())
            {
                command.CommandText = "UPDATE t SET x=2";
                await command.ExecuteNonQueryAsync(guard.Token);
            }
            scope.Complete();
        }
        await second.CloseAsync();
        KingbaseConnection.ClearPool(second);
        second.Dispose();
        await peer;
    }
}
