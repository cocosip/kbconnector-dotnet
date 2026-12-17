using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E171: native MySQL SchemaOnly describes a text command through COM_STMT_PREPARE metadata.</summary>
public sealed class MySqlSchemaOnlyTests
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchemaOnlyPreparesMetadataWithoutExecutionAndClosesTheStatement(bool closeConnection)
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
            Assert.Equal("SELECT ? AS id, name FROM t", Encoding.UTF8.GetString(prepare, 1, prepare.Length - 1));
            await WritePacketAsync(stream, 1, PrepareResponse(1, parameters: 1, columns: 2), guard.Token);
            await WritePacketAsync(stream, 2, Column("p", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, Column("id", 3), guard.Token);
            await WritePacketAsync(stream, 5, Column("name", 15), guard.Token);
            await WritePacketAsync(stream, 6, Eof(), guard.Token);

            var close = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal(new byte[] { 0x19, 1, 0, 0, 0 }, close);
            if (!closeConnection)
            {
                var query = await ReadPacketAsync(stream, guard.Token);
                Assert.Equal("SELECT 42", Encoding.UTF8.GetString(query, 1, query.Length - 1));
                await WritePacketAsync(stream, 1, new byte[] { 1 }, guard.Token);
                await WritePacketAsync(stream, 2, Column("v", 3), guard.Token);
                await WritePacketAsync(stream, 3, Eof(), guard.Token);
                await WritePacketAsync(stream, 4, Str("42"), guard.Token);
                await WritePacketAsync(stream, 5, Eof(), guard.Token);
            }
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using (var procedure = connection.CreateCommand())
        {
            procedure.CommandType = CommandType.StoredProcedure;
            procedure.CommandText = "not_described";
            await Assert.ThrowsAsync<NotSupportedException>(() => procedure.ExecuteReaderAsync(CommandBehavior.SchemaOnly, guard.Token));
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT :value AS id, name FROM t";
            command.Parameters.Add(new KingbaseParameter("value", 99));
            var behavior = CommandBehavior.SchemaOnly | (closeConnection ? CommandBehavior.CloseConnection : 0);
            using var reader = await command.ExecuteReaderAsync(behavior, guard.Token);
            Assert.Equal(2, reader.FieldCount);
            Assert.Equal("id", reader.GetName(0));
            Assert.Equal("name", reader.GetName(1));
            Assert.Equal(typeof(int), reader.GetFieldType(0));
            Assert.Equal(typeof(string), reader.GetFieldType(1));
            Assert.Equal(-1, reader.RecordsAffected);
            Assert.False(reader.HasRows);
            Assert.Equal(2, reader.GetColumnSchema().Count);
            Assert.False(await reader.ReadAsync(guard.Token));
            Assert.False(await reader.NextResultAsync(guard.Token));
        }
        Assert.Equal(closeConnection ? ConnectionState.Closed : ConnectionState.Open, connection.State);
        if (!closeConnection)
        {
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT 42";
            Assert.Equal(42, Convert.ToInt32(await query.ExecuteScalarAsync(guard.Token)));
        }
        await connection.CloseAsync();
        await peer;
    }

    [Fact]
    public async Task RejectedPrepareLeavesTheNativeSessionOpenForTheNextQuery()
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
            Assert.Equal("SELECT missing", Encoding.UTF8.GetString(prepare, 1, prepare.Length - 1));
            var error = new byte[] { 0xFF, 0x51, 0x04, (byte)'#', (byte)'4', (byte)'2', (byte)'P', (byte)'0', (byte)'1' }
                .Concat(Encoding.UTF8.GetBytes("missing")).ToArray();
            await WritePacketAsync(stream, 1, error, guard.Token);
            var query = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("SELECT 1", Encoding.UTF8.GetString(query, 1, query.Length - 1));
            await WritePacketAsync(stream, 1, new byte[] { 1 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("v", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, Str("1"), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT missing";
            var error = await Assert.ThrowsAsync<KingbaseException>(() => command.ExecuteReaderAsync(CommandBehavior.SchemaOnly, guard.Token));
            Assert.Equal("42P01", error.SqlState);
            Assert.Equal(ConnectionState.Open, connection.State);
        }
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT 1";
            Assert.Equal(1, Convert.ToInt32(await query.ExecuteScalarAsync(guard.Token)));
        }
        await connection.CloseAsync();
        await peer;
    }
}
