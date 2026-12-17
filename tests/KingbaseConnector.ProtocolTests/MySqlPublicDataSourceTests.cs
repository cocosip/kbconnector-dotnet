using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E156: immutable KingbaseDataSource/private pool work with the native MySQL backend.</summary>
public sealed class MySqlPublicDataSourceTests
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
    static byte[] Row(string value) => Str(value);
    static byte[] Column(string name, byte type) => Str("def").Concat(Str("")).Concat(Str("t")).Concat(Str("t"))
        .Concat(Str(name)).Concat(Str(name)).Concat(new byte[] { 0x0c, 33, 0, 0, 0, 0, 0, type, 0, 0, 0, 0, 0 }).ToArray();
    static byte[] Eof() => new byte[] { 0xFE, 0, 0, 2, 0 };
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
        await WritePacketAsync(stream, 1, new byte[] { 0, 0, 0, 0, 0, 0, 0 }, token);
    }
    static async Task ExpectScalarQueryAsync(Stream stream, string sql, string value, CancellationToken token)
    {
        var query = await ReadPacketAsync(stream, token);
        Assert.Equal(sql, Encoding.UTF8.GetString(query, 1, query.Length - 1));
        await SendScalarAsync(stream, value, token);
    }

    [Fact]
    public async Task DataSourceUsesPrivatePoolAndClearPoolDisposesItsSession()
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
            await ExpectScalarQueryAsync(stream, "SELECT 2", "2", guard.Token);
            await ExpectResetAsync(stream, guard.Token);
            await ExpectScalarQueryAsync(stream, "SELECT 1", "1", guard.Token);
            await ExpectScalarQueryAsync(stream, "SELECT 3", "3", guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=true;Max Pool Size=1;Application Name=mysql-ds-test")
            .Build();
        await using (var first = await dataSource.OpenConnectionAsync(guard.Token))
        {
            Assert.Equal("8.0.0-test", first.ServerVersion);
            using var command = first.CreateCommand();
            command.CommandText = "SELECT 2";
            Assert.Equal(2, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
            await first.CloseAsync();
        }
        await using (var second = await dataSource.OpenConnectionAsync(guard.Token))
        {
            using var command = second.CreateCommand();
            command.CommandText = "SELECT 3";
            Assert.Equal(3, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
            await second.CloseAsync();
        }
        dataSource.ClearPool();
        await peer;
    }
}
