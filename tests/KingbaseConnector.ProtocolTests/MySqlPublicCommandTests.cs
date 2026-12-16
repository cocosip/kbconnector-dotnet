using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E148: public KingbaseCommand execution over the native MySQL reader path.</summary>
public sealed class MySqlPublicCommandTests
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
    static byte[] Ok(int affected) => new byte[] { 0 }.Concat(new byte[] { (byte)affected, 0, 0, 0, 0, 0 }).ToArray();
    static byte[] Eof() => new byte[] { 0xFE, 0, 0, 2, 0 };
    static byte[] EofMore() => new byte[] { 0xFE, 0, 0, 0x0A, 0 };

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

    [Fact]
    public async Task ReaderScalarAndNonQueryUseNativeMySqlResults()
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

            var select = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("SELECT id, name, price, created FROM t", Encoding.UTF8.GetString(select, 1, select.Length - 1));
            await WritePacketAsync(stream, 1, new byte[] { 4 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("id", 3), guard.Token);
            await WritePacketAsync(stream, 3, Column("name", 15), guard.Token);
            await WritePacketAsync(stream, 4, Column("price", 246), guard.Token);
            await WritePacketAsync(stream, 5, Column("created", 12), guard.Token);
            await WritePacketAsync(stream, 6, Eof(), guard.Token);
            await WritePacketAsync(stream, 7, Row("7", "alice", "12.50", "2024-02-03 04:05:06"), guard.Token);
            await WritePacketAsync(stream, 8, Eof(), guard.Token);

            var scalar = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("SELECT 42", Encoding.UTF8.GetString(scalar, 1, scalar.Length - 1));
            await WritePacketAsync(stream, 1, new byte[] { 1 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("v", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, Row("42"), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);

            var update = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("UPDATE t SET x=1", Encoding.UTF8.GetString(update, 1, update.Length - 1));
            await WritePacketAsync(stream, 1, Ok(3), guard.Token);
        }, guard.Token);

        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id, name, price, created FROM t";
            using var reader = await command.ExecuteReaderAsync(guard.Token);
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(7, reader.GetInt32(0));
            Assert.Equal("alice", reader.GetString(1));
            Assert.Equal(12.50m, reader.GetDecimal(2));
            Assert.Equal(new DateTime(2024, 2, 3, 4, 5, 6), reader.GetDateTime(3));
            Assert.False(await reader.ReadAsync(guard.Token));
            Assert.False(await reader.NextResultAsync(guard.Token));
        }
        using (var scalar = connection.CreateCommand())
        {
            scalar.CommandText = "SELECT 42";
            Assert.Equal(42, Convert.ToInt32(await scalar.ExecuteScalarAsync(guard.Token)));
        }
        using (var update = connection.CreateCommand())
        {
            update.CommandText = "UPDATE t SET x=1";
            Assert.Equal(3, await update.ExecuteNonQueryAsync(guard.Token));
        }
        await connection.CloseAsync();
        await peer;
    }

    [Fact]
    public async Task NamedParametersAreBoundBeforeTheNativeQuery()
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
            var query = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("SELECT 'O\\'Reilly' AS name, 7 AS n", Encoding.UTF8.GetString(query, 1, query.Length - 1));
            await WritePacketAsync(stream, 1, new byte[] { 1 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("name", 15), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, Row("O'Reilly"), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT :name AS name, :n AS n";
        command.Parameters.Add(new KingbaseParameter("name", "O'Reilly"));
        command.Parameters.Add(new KingbaseParameter("n", 7));
        Assert.Equal("O'Reilly", await command.ExecuteScalarAsync(guard.Token));
        await connection.CloseAsync();
        await peer;
    }

    [Fact]
    public async Task ServerErrorMapsToKingbaseExceptionAndKeepsConnectionUsable()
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
            _ = await ReadPacketAsync(stream, guard.Token);
            var error = new byte[] { 0xFF, 0x26, 0x04, (byte)'#' }
                .Concat(Encoding.ASCII.GetBytes("23000Duplicate entry")).ToArray();
            await WritePacketAsync(stream, 1, error, guard.Token);
            var next = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("SELECT 1", Encoding.UTF8.GetString(next, 1, next.Length - 1));
            await WritePacketAsync(stream, 1, new byte[] { 1 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("v", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, Row("1"), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT x";
        var error = await Assert.ThrowsAsync<KingbaseException>(() => insert.ExecuteNonQueryAsync(guard.Token));
        Assert.Equal("23000", error.SqlState);
        Assert.Equal("Duplicate entry", error.MessageText);
        Assert.Equal(ConnectionState.Open, connection.State);
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT 1";
        Assert.Equal(1, Convert.ToInt32(await select.ExecuteScalarAsync(guard.Token)));
        await connection.CloseAsync();
        await peer;
    }

    [Fact]
    public async Task MultipleResultsAdvanceWithNextResultAndSingleResultStopsAfterFirst()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        async Task WriteTwoResultsAsync(Stream stream)
        {
            await WritePacketAsync(stream, 1, new byte[] { 1 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("a", 3), guard.Token);
            await WritePacketAsync(stream, 3, EofMore(), guard.Token);
            await WritePacketAsync(stream, 4, Row("1"), guard.Token);
            await WritePacketAsync(stream, 5, EofMore(), guard.Token);
            await WritePacketAsync(stream, 6, new byte[] { 1 }, guard.Token);
            await WritePacketAsync(stream, 7, Column("a", 3), guard.Token);
            await WritePacketAsync(stream, 8, Eof(), guard.Token);
            await WritePacketAsync(stream, 9, Row("2"), guard.Token);
            await WritePacketAsync(stream, 10, Eof(), guard.Token);
        }
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await WritePacketAsync(stream, 0, Greeting(), guard.Token);
            _ = await ReadPacketAsync(stream, guard.Token);
            await WritePacketAsync(stream, 2, Ok(0), guard.Token);
            var firstQuery = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("CALL two()", Encoding.UTF8.GetString(firstQuery, 1, firstQuery.Length - 1));
            await WriteTwoResultsAsync(stream);
            var secondQuery = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("CALL two()", Encoding.UTF8.GetString(secondQuery, 1, secondQuery.Length - 1));
            await WriteTwoResultsAsync(stream);
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CALL two()";
            using var reader = await command.ExecuteReaderAsync(guard.Token);
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(1, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
            Assert.True(await reader.NextResultAsync(guard.Token));
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(2, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
            Assert.False(await reader.NextResultAsync(guard.Token));
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CALL two()";
            using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, guard.Token);
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(1, reader.GetInt32(0));
            Assert.False(await reader.NextResultAsync(guard.Token));
        }
        await connection.CloseAsync();
        await peer;
    }

    [Fact]
    public async Task CloseConnectionBehaviorClosesOnReaderDispose()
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
            _ = await ReadPacketAsync(stream, guard.Token);
            await WritePacketAsync(stream, 1, new byte[] { 1 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("v", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, Row("1"), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT 1";
            using (var reader = await command.ExecuteReaderAsync(CommandBehavior.CloseConnection, guard.Token))
            {
                Assert.True(await reader.ReadAsync(guard.Token));
                Assert.Equal(1, reader.GetInt32(0));
            }
        }
        Assert.Equal(ConnectionState.Closed, connection.State);
        await peer;
    }

    [Fact]
    public async Task StoredProcedureUsesCallAndRejectsReturnValueParameters()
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
            var query = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("CALL add_proc(2, 'x')", Encoding.UTF8.GetString(query, 1, query.Length - 1));
            await WritePacketAsync(stream, 1, new byte[] { 1 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("result", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, Row("5"), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using (var command = connection.CreateCommand())
        {
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = "add_proc";
            command.Parameters.Add(new KingbaseParameter("a", 2));
            command.Parameters.Add(new KingbaseParameter("b", "x"));
            Assert.Equal(5, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
        }
        using (var output = connection.CreateCommand())
        {
            output.CommandType = CommandType.StoredProcedure;
            output.CommandText = "out_proc";
            output.Parameters.Add(new KingbaseParameter("v", 1) { Direction = ParameterDirection.ReturnValue });
            await Assert.ThrowsAsync<NotSupportedException>(() => output.ExecuteNonQueryAsync(guard.Token));
        }
        await connection.CloseAsync();
        await peer;
    }

    [Fact]
    public async Task StoredProcedureOutputAndInputOutputMapThroughUserVariables()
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
            async Task ExpectOkAsync(string sql)
            {
                var packet = await ReadPacketAsync(stream, guard.Token);
                Assert.Equal(sql, Encoding.UTF8.GetString(packet, 1, packet.Length - 1));
                await WritePacketAsync(stream, 1, Ok(0), guard.Token);
            }
            await ExpectOkAsync("SET @kb_param_1 = 5");
            var call = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("CALL proc_io(2, @kb_param_1, @kb_param_2)", Encoding.UTF8.GetString(call, 1, call.Length - 1));
            await WritePacketAsync(stream, 1, new byte[] { 1 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("r", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, Row("7"), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
            var output = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("SELECT @kb_param_1 AS `b`, @kb_param_2 AS `c`", Encoding.UTF8.GetString(output, 1, output.Length - 1));
            await WritePacketAsync(stream, 1, new byte[] { 2 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("b", 3), guard.Token);
            await WritePacketAsync(stream, 3, Column("c", 15), guard.Token);
            await WritePacketAsync(stream, 4, Eof(), guard.Token);
            await WritePacketAsync(stream, 5, Row("6", "done"), guard.Token);
            await WritePacketAsync(stream, 6, Eof(), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "proc_io";
        var input = new KingbaseParameter("a", 2);
        var inout = new KingbaseParameter("b", 5) { Direction = ParameterDirection.InputOutput };
        var output = new KingbaseParameter("c", null) { Direction = ParameterDirection.Output };
        command.Parameters.Add(input);
        command.Parameters.Add(inout);
        command.Parameters.Add(output);
        using (var reader = await command.ExecuteReaderAsync(guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(7, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        Assert.Equal(6, inout.Value);
        Assert.Equal("done", output.Value);
        await connection.CloseAsync();
        await peer;
    }
}
