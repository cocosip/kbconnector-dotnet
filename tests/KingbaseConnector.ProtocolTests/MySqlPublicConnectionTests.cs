using System.Net;
using System.Net.Sockets;
using System.Data;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E147: public KingbaseConnection Open/Close routing for Wire Protocol=MySql.</summary>
public sealed class MySqlPublicConnectionTests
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
    static string ConnectionString(int port, bool pooling = false) =>
        $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling={(pooling ? "true" : "false")}";

    [Fact]
    public async Task PublicConnectionOpensReadsServerVersionAndClosesNativeSession()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var disconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await WritePacketAsync(stream, 0, Greeting(), guard.Token);
            _ = await ReadPacketAsync(stream, guard.Token);
            await WritePacketAsync(stream, 2, new byte[] { 0, 0, 0, 0, 0, 0, 0 }, guard.Token);
            var read = await stream.ReadAsync(new byte[1], guard.Token);
            disconnected.TrySetResult(read == 0);
        }, guard.Token);
        using var connection = new KingbaseConnection(ConnectionString(port));
        Assert.Equal(ConnectionState.Closed, connection.State);
        await connection.OpenAsync(guard.Token);
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.Equal("8.0.0-test", connection.ServerVersion);
        await connection.CloseAsync();
        Assert.Equal(ConnectionState.Closed, connection.State);
        await peer;
        Assert.True(await disconnected.Task);
    }

    [Fact]
    public async Task PublicConnectionAcceptsNativeMySqlPooling()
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
        using var connection = new KingbaseConnection(ConnectionString(port, pooling: true));
        await connection.OpenAsync(guard.Token);
        Assert.Equal(ConnectionState.Open, connection.State);
        await connection.CloseAsync();
        KingbaseConnection.ClearPool(connection);
        await peer;
    }

    [Fact]
    public async Task AuthenticationErrorMapsToPublicKingbaseExceptionAndStaysClosed()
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
            var error = new byte[] { 0xFF, 0x15, 0x04, (byte)'#' }
                .Concat(Encoding.ASCII.GetBytes("28000Access denied")).ToArray();
            await WritePacketAsync(stream, 2, error, guard.Token);
        }, guard.Token);
        using var connection = new KingbaseConnection(ConnectionString(port));
        var error = await Assert.ThrowsAsync<KingbaseException>(() => connection.OpenAsync(guard.Token));
        Assert.Equal("28000", error.SqlState);
        Assert.Equal("Access denied", error.MessageText);
        Assert.Equal(ConnectionState.Closed, connection.State);
        await peer;
    }

    [Fact]
    public async Task ChangeDatabaseUsesBacktickQuotedUseAndKeepsStateOnFailure()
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
            async Task ExpectUse(string expected, byte[] response)
            {
                var query = await ReadPacketAsync(stream, guard.Token);
                Assert.Equal(expected, Encoding.UTF8.GetString(query, 1, query.Length - 1));
                await WritePacketAsync(stream, 1, response, guard.Token);
            }
            await ExpectUse("USE `new``db`", new byte[] { 0, 0, 0, 0, 0, 0, 0 });
            await ExpectUse("USE `next`", new byte[] { 0, 0, 0, 0, 0, 0, 0 });
            await ExpectUse("USE `missing`", new byte[] { 0xFF, 0x48, 0x04, (byte)'#', (byte)'4', (byte)'2', (byte)'0', (byte)'0', (byte)'0' }
                .Concat(Encoding.ASCII.GetBytes("Unknown database")).ToArray());
        }, guard.Token);
        using var connection = new KingbaseConnection(ConnectionString(port));
        await connection.OpenAsync(guard.Token);
        connection.ChangeDatabase("new`db");
        Assert.Equal("new`db", connection.Database);
        await connection.ChangeDatabaseAsync("next", guard.Token);
        Assert.Equal("next", connection.Database);
        var error = await Assert.ThrowsAsync<KingbaseException>(() => connection.ChangeDatabaseAsync("missing", guard.Token));
        Assert.Equal("42000", error.SqlState);
        Assert.Equal("next", connection.Database);
        Assert.Equal(ConnectionState.Open, connection.State);
        await connection.CloseAsync();
        await peer;
    }
}
