using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E155: native MySQL pooling reuses validated sessions and enforces capacity/wait timeout.</summary>
public sealed class MySqlPublicPoolingTests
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
    static byte[] Str(string value) { var bytes = Encoding.UTF8.GetBytes(value); return new[] { (byte)bytes.Length }.Concat(bytes).ToArray(); }
    static byte[] Row(params string?[] values) => values.SelectMany(value => value is null ? new byte[] { 0xFB } : Str(value)).ToArray();
    static byte[] Column(string name, byte type) => Str("def").Concat(Str("")).Concat(Str("t")).Concat(Str("t"))
        .Concat(Str(name)).Concat(Str(name)).Concat(new byte[] { 0x0c, 33, 0, 0, 0, 0, 0, type, 0, 0, 0, 0, 0 }).ToArray();
    static byte[] Eof() => new byte[] { 0xFE, 0, 0, 2, 0 };
    static byte[] Ok(int affected) => new byte[] { 0, (byte)affected, 0, 0, 0, 0, 0 };
    static byte[] ResetError() => new byte[] { 0xFF, 0x51, 0x04, (byte)'#', (byte)'H', (byte)'Y', (byte)'0', (byte)'0', (byte)'0' }
        .Concat(Encoding.UTF8.GetBytes("reset refused")).ToArray();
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
    static async Task SendScalarAsync(Stream stream, string value, CancellationToken token)
    {
        await WritePacketAsync(stream, 1, new byte[] { 1 }, token);
        await WritePacketAsync(stream, 2, Column("v", 3), token);
        await WritePacketAsync(stream, 3, Eof(), token);
        await WritePacketAsync(stream, 4, Row(value), token);
        await WritePacketAsync(stream, 5, Eof(), token);
    }
    static async Task ExpectResetAsync(Stream stream, CancellationToken token)
    {
        var reset = await ReadPacketAsync(stream, token);
        Assert.Equal(new byte[] { 0x1F }, reset);
        await WritePacketAsync(stream, 1, Ok(0), token);
    }
    static string ConnectionString(int port, int timeout = 5, int idleLifetime = 0) =>
        $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout={timeout};Pooling=true;Max Pool Size=1" +
        (idleLifetime > 0 ? $";Connection Idle Lifetime={idleLifetime}" : "");

    [Fact]
    public async Task PooledConnectionsReuseAndValidateTheNativeSession()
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
            await ExpectResetAsync(stream, guard.Token);
            var validation = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("SELECT 1", Encoding.UTF8.GetString(validation, 1, validation.Length - 1));
            await SendScalarAsync(stream, "1", guard.Token);
            var query = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("SELECT 2", Encoding.UTF8.GetString(query, 1, query.Length - 1));
            await SendScalarAsync(stream, "2", guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        var connectionString = ConnectionString(port);
        using (var first = new KingbaseConnection(connectionString))
        {
            await first.OpenAsync(guard.Token);
            await first.CloseAsync();
        }
        using (var second = new KingbaseConnection(connectionString))
        {
            await second.OpenAsync(guard.Token);
            using var command = second.CreateCommand();
            command.CommandText = "SELECT 2";
            Assert.Equal(2, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
            await second.CloseAsync();
            KingbaseConnection.ClearPool(second);
        }
        await peer;
    }

    [Fact]
    public async Task RejectedResetDisposesIdleSessionAndOpensFreshConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using (var socket = await listener.AcceptTcpClientAsync(guard.Token))
            using (var stream = socket.GetStream())
            {
                await WritePacketAsync(stream, 0, Greeting(), guard.Token);
                _ = await ReadPacketAsync(stream, guard.Token);
                await WritePacketAsync(stream, 2, Ok(0), guard.Token);
                var reset = await ReadPacketAsync(stream, guard.Token);
                Assert.Equal(new byte[] { 0x1F }, reset);
                await WritePacketAsync(stream, 1, ResetError(), guard.Token);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }
            using (var socket = await listener.AcceptTcpClientAsync(guard.Token))
            using (var stream = socket.GetStream())
            {
                await WritePacketAsync(stream, 0, Greeting(), guard.Token);
                _ = await ReadPacketAsync(stream, guard.Token);
                await WritePacketAsync(stream, 2, Ok(0), guard.Token);
                var query = await ReadPacketAsync(stream, guard.Token);
                Assert.Equal("SELECT 2", Encoding.UTF8.GetString(query, 1, query.Length - 1));
                await SendScalarAsync(stream, "2", guard.Token);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }
        }, guard.Token);
        var connectionString = ConnectionString(port);
        using (var first = new KingbaseConnection(connectionString))
        {
            await first.OpenAsync(guard.Token);
            await first.CloseAsync();
        }
        using (var second = new KingbaseConnection(connectionString))
        {
            await second.OpenAsync(guard.Token);
            using var command = second.CreateCommand();
            command.CommandText = "SELECT 2";
            Assert.Equal(2, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
            await second.CloseAsync();
            KingbaseConnection.ClearPool(second);
        }
        await peer;
    }

    [Fact]
    public async Task PoolCapacityTimeoutFailsTheSecondOpenAndConnectionStaysClosed()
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
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        var connectionString = ConnectionString(port, timeout: 1);
        using var first = new KingbaseConnection(connectionString);
        await first.OpenAsync(guard.Token);
        using var second = new KingbaseConnection(connectionString);
        await Assert.ThrowsAsync<TimeoutException>(() => second.OpenAsync(guard.Token));
        Assert.Equal(ConnectionState.Closed, second.State);
        await first.CloseAsync();
        KingbaseConnection.ClearPool(first);
        await peer;
    }

    [Fact]
    public async Task ClosingWithActiveTransactionDisposesPooledSessionInsteadOfReusing()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            static async Task ExpectOkAsync(Stream stream, string expected, CancellationToken token)
            {
                var packet = await ReadPacketAsync(stream, token);
                Assert.Equal(expected, Encoding.UTF8.GetString(packet, 1, packet.Length - 1));
                await WritePacketAsync(stream, 1, Ok(0), token);
            }
            using (var socket = await listener.AcceptTcpClientAsync(guard.Token))
            using (var stream = socket.GetStream())
            {
                await WritePacketAsync(stream, 0, Greeting(), guard.Token);
                _ = await ReadPacketAsync(stream, guard.Token);
                await WritePacketAsync(stream, 2, Ok(0), guard.Token);
                await ExpectOkAsync(stream, "SET TRANSACTION ISOLATION LEVEL READ COMMITTED", guard.Token);
                await ExpectOkAsync(stream, "START TRANSACTION", guard.Token);
                await ExpectOkAsync(stream, "UPDATE t SET x=1", guard.Token);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }
            using (var socket = await listener.AcceptTcpClientAsync(guard.Token))
            using (var stream = socket.GetStream())
            {
                await WritePacketAsync(stream, 0, Greeting(), guard.Token);
                _ = await ReadPacketAsync(stream, guard.Token);
                await WritePacketAsync(stream, 2, Ok(0), guard.Token);
                var query = await ReadPacketAsync(stream, guard.Token);
                Assert.Equal("SELECT 2", Encoding.UTF8.GetString(query, 1, query.Length - 1));
                await SendScalarAsync(stream, "2", guard.Token);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }
        }, guard.Token);
        var connectionString = ConnectionString(port);
        using (var first = new KingbaseConnection(connectionString))
        {
            await first.OpenAsync(guard.Token);
            var transaction = await first.BeginTransactionAsync(guard.Token);
            using var update = first.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE t SET x=1";
            await update.ExecuteNonQueryAsync(guard.Token);
            await first.CloseAsync();
            Assert.Equal(ConnectionState.Closed, first.State);
        }
        KingbaseConnection second = new(connectionString);
        await second.OpenAsync(guard.Token);
        using (var command = second.CreateCommand())
        {
            command.CommandText = "SELECT 2";
            Assert.Equal(2, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
        }
        await second.CloseAsync();
        KingbaseConnection.ClearPool(second);
        second.Dispose();
        await peer;
    }

    [Fact]
    public async Task IdleLifetimeExpiryDisposesIdleSessionAndNextOpenUsesFreshSocket()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using (var socket = await listener.AcceptTcpClientAsync(guard.Token))
            using (var stream = socket.GetStream())
            {
                await WritePacketAsync(stream, 0, Greeting(), guard.Token);
                _ = await ReadPacketAsync(stream, guard.Token);
                await WritePacketAsync(stream, 2, Ok(0), guard.Token);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }
            using (var socket = await listener.AcceptTcpClientAsync(guard.Token))
            using (var stream = socket.GetStream())
            {
                await WritePacketAsync(stream, 0, Greeting(), guard.Token);
                _ = await ReadPacketAsync(stream, guard.Token);
                await WritePacketAsync(stream, 2, Ok(0), guard.Token);
                var query = await ReadPacketAsync(stream, guard.Token);
                Assert.Equal("SELECT 2", Encoding.UTF8.GetString(query, 1, query.Length - 1));
                await SendScalarAsync(stream, "2", guard.Token);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }
        }, guard.Token);
        var connectionString = ConnectionString(port, idleLifetime: 1);
        using (var first = new KingbaseConnection(connectionString))
        {
            await first.OpenAsync(guard.Token);
            await first.CloseAsync();
        }
        await Task.Delay(1100, guard.Token);
        using (var second = new KingbaseConnection(connectionString))
        {
            await second.OpenAsync(guard.Token);
            using var command = second.CreateCommand();
            command.CommandText = "SELECT 2";
            Assert.Equal(2, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
            await second.CloseAsync();
            KingbaseConnection.ClearPool(second);
        }
        await peer;
    }

    [Fact]
    public async Task BackgroundPruningDisposesExpiredIdleSessionBeyondMinimumPoolSize()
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
            await WritePacketAsync(stream, 2, Ok(0), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        var connectionString = ConnectionString(port, idleLifetime: 1) + ";Connection Pruning Interval=1;Minimum Pool Size=0";
        using var connection = new KingbaseConnection(connectionString);
        await connection.OpenAsync(guard.Token);
        await connection.CloseAsync();
        await peer;
        KingbaseConnection.ClearPool(connection);
    }
}
