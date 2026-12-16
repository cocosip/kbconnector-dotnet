using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E150: public native MySQL transactions, isolation levels and savepoints.</summary>
public sealed class MySqlPublicTransactionTests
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
    static async Task ExpectCommandAsync(Stream stream, string expected, CancellationToken token)
    {
        var query = await ReadPacketAsync(stream, token);
        Assert.Equal(expected, Encoding.UTF8.GetString(query, 1, query.Length - 1));
        await WritePacketAsync(stream, 1, new byte[] { 0, 0, 0, 0, 0, 0, 0 }, token);
    }

    [Fact]
    public async Task PublicTransactionsSetIsolationRunSavepointsCommitAndRollback()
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
            await ExpectCommandAsync(stream, "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE", guard.Token);
            await ExpectCommandAsync(stream, "START TRANSACTION", guard.Token);
            await ExpectCommandAsync(stream, "UPDATE t SET x=1", guard.Token);
            await ExpectCommandAsync(stream, "SAVEPOINT `sp``1`", guard.Token);
            await ExpectCommandAsync(stream, "ROLLBACK TO SAVEPOINT `sp``1`", guard.Token);
            await ExpectCommandAsync(stream, "COMMIT", guard.Token);
            await ExpectCommandAsync(stream, "SET TRANSACTION ISOLATION LEVEL READ COMMITTED", guard.Token);
            await ExpectCommandAsync(stream, "START TRANSACTION READ WRITE", guard.Token);
            await ExpectCommandAsync(stream, "ROLLBACK", guard.Token);
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, guard.Token))
        {
            Assert.Equal(IsolationLevel.Serializable, transaction.IsolationLevel);
            Assert.Same(connection, transaction.Connection);
            using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE t SET x=1";
                Assert.Equal(0, await update.ExecuteNonQueryAsync(guard.Token));
            }
            await transaction.SaveAsync("sp`1", guard.Token);
            await transaction.RollbackAsync("sp`1", guard.Token);
            await transaction.CommitAsync(guard.Token);
            Assert.Null(transaction.Connection);
        }
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.Unspecified, readOnly: false, guard.Token))
        {
            Assert.Equal(IsolationLevel.ReadCommitted, transaction.IsolationLevel);
            await transaction.RollbackAsync(guard.Token);
            Assert.Null(transaction.Connection);
        }
        Assert.Equal(ConnectionState.Open, connection.State);
        await connection.CloseAsync();
        await peer;
    }
}
