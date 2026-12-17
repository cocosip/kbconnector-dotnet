using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E173: a prepared native MySQL Text command executes through COM_STMT_EXECUTE and binary rows.</summary>
public sealed class MySqlPreparedExecutionTests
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
    static byte[] Column(string name, byte type) => Str("def").Concat(Str("")).Concat(Str("t")).Concat(Str("t"))
        .Concat(Str(name)).Concat(Str(name)).Concat(new byte[] { 0x0c, 33, 0, 0, 0, 0, 0, type, 0, 0, 0, 0, 0 }).ToArray();
    static byte[] Eof() => new byte[] { 0xFE, 0, 0, 2, 0 };
    static byte[] PrepareResponse(uint id, int parameters, int columns) => new byte[]
    {
        0, (byte)id, (byte)(id >> 8), (byte)(id >> 16), (byte)(id >> 24),
        (byte)columns, (byte)(columns >> 8), (byte)parameters, (byte)(parameters >> 8), 0, 0, 0
    };
    static byte[] ExpectedExecute(string label, int number) => new byte[]
    {
        0x17, 7, 0, 0, 0, 0, 1, 0, 0, 0,
        0x04, 0x01,
        0xFD, 0x00, 0x00,
        0x03, 0x00, 0x00,
        0x06, 0x00, 0x00
    }.Concat(Str(label)).Concat(BitConverter.GetBytes(number)).ToArray();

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

    static async Task SendBinaryRowAsync(Stream stream, string label, int number, CancellationToken token)
    {
        var row = new byte[] { 0x00, 0x10 }.Concat(Str(label)).Concat(BitConverter.GetBytes(number)).ToArray();
        await WritePacketAsync(stream, 6, row, token);
        await WritePacketAsync(stream, 7, Eof(), token);
    }

    [Fact]
    public async Task PreparedCommandExecutesThroughBinaryProtocolAndReusesStatement()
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

            var prepare = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal(0x16, prepare[0]);
            Assert.Equal("SELECT ? AS label, ? AS n, ? AS missing", Encoding.UTF8.GetString(prepare, 1, prepare.Length - 1));
            await WritePacketAsync(stream, 1, PrepareResponse(7, parameters: 3, columns: 3), guard.Token);
            for (var i = 0; i < 3; i++) await WritePacketAsync(stream, i + 2, Column("p", 253), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
            await WritePacketAsync(stream, 6, Column("label", 253), guard.Token);
            await WritePacketAsync(stream, 7, Column("n", 3), guard.Token);
            await WritePacketAsync(stream, 8, Column("missing", 3), guard.Token);
            await WritePacketAsync(stream, 9, Eof(), guard.Token);

            var first = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal(ExpectedExecute("O'Reilly", 42), first);
            await WritePacketAsync(stream, 1, new byte[] { 3 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("label", 253), guard.Token);
            await WritePacketAsync(stream, 3, Column("n", 3), guard.Token);
            await WritePacketAsync(stream, 4, Column("missing", 3), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
            await SendBinaryRowAsync(stream, "O'Reilly", 42, guard.Token);

            var second = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal(ExpectedExecute("again", 7), second);
            await WritePacketAsync(stream, 1, new byte[] { 3 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("label", 253), guard.Token);
            await WritePacketAsync(stream, 3, Column("n", 3), guard.Token);
            await WritePacketAsync(stream, 4, Column("missing", 3), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
            await SendBinaryRowAsync(stream, "again", 7, guard.Token);

            var close = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal(new byte[] { 0x19, 7, 0, 0, 0 }, close);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT :label AS label, :n AS n, :missing AS missing";
        var number = new KingbaseParameter("n", 42);
        var label = new KingbaseParameter("label", "O'Reilly");
        var missing = new KingbaseParameter("missing", DBNull.Value);
        command.Parameters.Add(number);
        command.Parameters.Add(label);
        command.Parameters.Add(missing);
        await command.PrepareAsync(guard.Token);
        using (var reader = await command.ExecuteReaderAsync(guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal("O'Reilly", reader.GetString(0));
            Assert.Equal(42, reader.GetInt32(1));
            Assert.True(reader.IsDBNull(2));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        number.Value = 7;
        label.Value = "again";
        using (var reader = await command.ExecuteReaderAsync(guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal("again", reader.GetString(0));
            Assert.Equal(7, reader.GetInt32(1));
            Assert.True(reader.IsDBNull(2));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        await command.UnprepareAsync(guard.Token);
        await connection.CloseAsync();
        await peer;
    }

    [Fact]
    public async Task PreparedExecuteErrorKeepsSessionUsableAndParameterChangesRequirePrepare()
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

            var prepare = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal(0x16, prepare[0]);
            Assert.Equal("SELECT ?", Encoding.UTF8.GetString(prepare, 1, prepare.Length - 1));
            await WritePacketAsync(stream, 1, PrepareResponse(9, parameters: 1, columns: 1), guard.Token);
            await WritePacketAsync(stream, 2, Column("p", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, Column("v", 3), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);

            var execute = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal(new byte[] { 0x17, 9, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 3, 0, 0, 5, 0, 0, 0 }, execute);
            var error = new byte[] { 0xFF, 0x51, 0x04, (byte)'#', (byte)'4', (byte)'2', (byte)'0', (byte)'0', (byte)'0' }
                .Concat(Encoding.UTF8.GetBytes("prepared failure")).ToArray();
            await WritePacketAsync(stream, 1, error, guard.Token);

            var query = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal(0x03, query[0]);
            Assert.Equal("SELECT 2", Encoding.UTF8.GetString(query, 1, query.Length - 1));
            await WritePacketAsync(stream, 1, new byte[] { 1 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("v", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, Str("2"), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ?";
        command.Parameters.Add(new KingbaseParameter("value", 5));
        await command.PrepareAsync(guard.Token);
        var error = await Assert.ThrowsAsync<KingbaseException>(() => command.ExecuteScalarAsync(guard.Token));
        Assert.Equal("42000", error.SqlState);
        Assert.Equal(ConnectionState.Open, connection.State);

        command.Parameters.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => command.ExecuteScalarAsync(guard.Token));
        Assert.Equal(ConnectionState.Open, connection.State);

        command.CommandText = "SELECT 2";
        Assert.Equal(2, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
        await connection.CloseAsync();
        await peer;
    }

    [Fact]
    public async Task PreparedDmlDecodesOkAffectedRowsWithoutResultColumns()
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
            var prepare = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal(0x16, prepare[0]);
            Assert.Equal("UPDATE t SET x = ?", Encoding.UTF8.GetString(prepare, 1, prepare.Length - 1));
            await WritePacketAsync(stream, 1, PrepareResponse(4, parameters: 1, columns: 0), guard.Token);
            await WritePacketAsync(stream, 2, Column("p", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            var execute = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal(new byte[] { 0x17, 4, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 3, 0, 0, 3, 0, 0, 0 }, execute);
            await WritePacketAsync(stream, 1, new byte[] { 0x00, 3, 0, 2, 0, 0, 0 }, guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE t SET x = ?";
        command.Parameters.Add(new KingbaseParameter("value", 3));
        await command.PrepareAsync(guard.Token);
        Assert.Equal(3, await command.ExecuteNonQueryAsync(guard.Token));
        await connection.CloseAsync();
        await peer;
    }
}
