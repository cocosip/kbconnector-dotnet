using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E151: cancellation/timeout of a native MySQL command retires the session as Broken.</summary>
public sealed class MySqlPublicCancellationTests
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
    static async Task<Stream> WaitForHangingQueryAsync(TcpListener listener, CancellationToken token)
    {
        var socket = await listener.AcceptTcpClientAsync(token);
        var stream = socket.GetStream();
        await WritePacketAsync(stream, 0, Greeting(), token);
        _ = await ReadPacketAsync(stream, token);
        await WritePacketAsync(stream, 2, new byte[] { 0, 0, 0, 0, 0, 0, 0 }, token);
        var query = await ReadPacketAsync(stream, token);
        Assert.Equal("SELECT SLEEP(10)", Encoding.UTF8.GetString(query, 1, query.Length - 1));
        return stream;
    }

    [Fact]
    public async Task CallerCancellationRetiresNativeSessionAsBroken()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var stream = await WaitForHangingQueryAsync(listener, guard.Token);
            var eof = await stream.ReadAsync(new byte[1], guard.Token);
            Assert.Equal(0, eof);
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT SLEEP(10)";
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command.ExecuteScalarAsync(cancel.Token));
        Assert.Equal(ConnectionState.Broken, connection.State);
        using var next = connection.CreateCommand();
        next.CommandText = "SELECT 1";
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.ExecuteScalarAsync(guard.Token));
        await connection.CloseAsync();
        Assert.Equal(ConnectionState.Closed, connection.State);
        await peer;
    }

    [Fact]
    public async Task CommandTimeoutRetiresNativeSessionAsBroken()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var stream = await WaitForHangingQueryAsync(listener, guard.Token);
            var eof = await stream.ReadAsync(new byte[1], guard.Token);
            Assert.Equal(0, eof);
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandTimeout = 1;
        command.CommandText = "SELECT SLEEP(10)";
        await Assert.ThrowsAsync<TimeoutException>(() => command.ExecuteScalarAsync(guard.Token));
        Assert.Equal(ConnectionState.Broken, connection.State);
        await connection.CloseAsync();
        await peer;
    }
}
