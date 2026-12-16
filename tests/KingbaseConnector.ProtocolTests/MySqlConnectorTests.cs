using System.Net;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E143: connection-string factory for the native MySQL wire session.</summary>
public sealed class MySqlConnectorTests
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
    static byte[] Ok() => new byte[] { 0, 0, 0, 0, 0, 0, 0 };

    [Fact]
    public async Task OpensLoopbackSessionAndRunsQuery()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await WritePacketAsync(stream, 0, Greeting(), guard.Token);
            var response = await ReadPacketAsync(stream, guard.Token);
            Assert.Contains("user", Encoding.UTF8.GetString(response));
            await WritePacketAsync(stream, 2, Ok(), guard.Token);
            var query = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("SELECT 1", Encoding.UTF8.GetString(query, 1, query.Length - 1));
            await WritePacketAsync(stream, 1, Ok(), guard.Token);
        }, guard.Token);
        using var session = await PgMySqlConnector.OpenAsync(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5", guard.Token);
        var result = await session.QueryAsync("SELECT 1", guard.Token);
        Assert.Empty(result.Rows);
        await peer;
    }

    [Fact]
    public async Task UsesPasswordProviderWithoutConnectionStringPassword()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await WritePacketAsync(stream, 0, Greeting(), guard.Token);
            var response = await ReadPacketAsync(stream, guard.Token);
            var expected = PgMySqlHandshake.Scramble(PgMySqlHandshake.NativePassword, "provided", Seed);
            Assert.Contains(expected, response);
            await WritePacketAsync(stream, 2, Ok(), guard.Token);
        }, guard.Token);
        using var session = await PgMySqlConnector.OpenAsync(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5",
            guard.Token, (_, _) => Task.FromResult("provided"));
        Assert.NotNull(session);
        await peer;
    }

    [Fact]
    public async Task FallsThroughRefusedEndpointAndRejectsNonMySqlWire()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start();
        var closedPort = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await WritePacketAsync(stream, 0, Greeting(), guard.Token);
            _ = await ReadPacketAsync(stream, guard.Token);
            await WritePacketAsync(stream, 2, Ok(), guard.Token);
        }, guard.Token);
        using var session = await PgMySqlConnector.OpenAsync(
            $"Host=127.0.0.1,127.0.0.1;Port={closedPort},{port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5", guard.Token);
        Assert.NotNull(session);
        await peer;
        await Assert.ThrowsAsync<ArgumentException>(() => PgMySqlConnector.OpenAsync(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=PostgreSql;SSL Mode=Disable;Timeout=5", guard.Token));
    }
}
