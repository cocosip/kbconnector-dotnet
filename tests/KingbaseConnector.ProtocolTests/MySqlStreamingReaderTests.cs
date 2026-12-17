using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E176: native MySQL SequentialAccess readers stream rows as they arrive instead of buffering the whole result.</summary>
public sealed class MySqlStreamingReaderTests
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
    static byte[] LenEnc(int length) =>
        length < 0xFB ? new[] { (byte)length }
        : length <= 0xFFFF ? new byte[] { 0xFC, (byte)length, (byte)(length >> 8) }
        : length <= 0xFFFFFF ? new byte[] { 0xFD, (byte)length, (byte)(length >> 8), (byte)(length >> 16) }
        : new byte[] { 0xFE, (byte)length, (byte)(length >> 8), (byte)(length >> 16), (byte)(length >> 24), 0, 0, 0, 0 };
    static byte[] Str(string? value)
    {
        if (value is null) return new byte[] { 0xFB };
        var bytes = Encoding.UTF8.GetBytes(value);
        return LenEnc(bytes.Length).Concat(bytes).ToArray();
    }
    static byte[] Row(params string?[] values) => values.SelectMany(Str).ToArray();
    static byte[] Column(string name, byte type) => Str("def").Concat(Str("")).Concat(Str("t")).Concat(Str("t"))
        .Concat(Str(name)).Concat(Str(name)).Concat(new byte[] { 0x0c, 33, 0, 0, 0, 0, 0, type, 0, 0, 0, 0, 0 }).ToArray();
    static byte[] Eof(bool more = false) => new byte[] { 0xFE, 0, 0, (byte)(more ? 0x0A : 0x02), 0 };
    static byte[] Ok(bool more = false, byte affected = 0) => new byte[] { 0, affected, 0, (byte)(more ? 0x0A : 0x02), 0, 0, 0 };
    static byte[] PrepareResponse(uint id, int parameters, int columns) => new byte[]
    {
        0, (byte)id, (byte)(id >> 8), (byte)(id >> 16), (byte)(id >> 24),
        (byte)columns, (byte)(columns >> 8), (byte)parameters, (byte)(parameters >> 8), 0, 0, 0
    };
    static byte[] Error(string sqlState, string message) =>
        new byte[] { 0xFF, 0x51, 0x04, (byte)'#', (byte)sqlState[0], (byte)sqlState[1], (byte)sqlState[2], (byte)sqlState[3], (byte)sqlState[4] }
            .Concat(Encoding.UTF8.GetBytes(message)).ToArray();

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
    static async Task<byte[]?> TryReadPacketAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        var offset = 0;
        while (offset < header.Length)
        {
            var read = await stream.ReadAsync(header, offset, header.Length - offset, token);
            if (read == 0) return offset == 0 ? null : throw new EndOfStreamException();
            offset += read;
        }
        var length = header[0] | (header[1] << 8) | (header[2] << 16);
        var payload = new byte[length];
        await ReadExactAsync(stream, payload, token);
        return payload;
    }
    static async Task WritePacketAsync(Stream stream, int seq, byte[] payload, CancellationToken token)
    {
        var header = new byte[] { (byte)payload.Length, (byte)(payload.Length >> 8), (byte)(payload.Length >> 16), (byte)seq };
        await stream.WriteAsync(header, token); await stream.WriteAsync(payload, token); await stream.FlushAsync(token);
    }
    static async Task WriteRawPacketHeaderAsync(Stream stream, int length, int seq, CancellationToken token)
    {
        var header = new byte[] { (byte)length, (byte)(length >> 8), (byte)(length >> 16), (byte)seq };
        await stream.WriteAsync(header, token); await stream.FlushAsync(token);
    }
    static async Task<int> SendHeaderAsync(Stream stream, int seq, params (string Name, byte Type)[] columns)
    {
        await WritePacketAsync(stream, seq++, LenEnc(columns.Length), default);
        foreach (var column in columns) await WritePacketAsync(stream, seq++, Column(column.Name, column.Type), default);
        await WritePacketAsync(stream, seq++, Eof(), default);
        return seq;
    }
    static async Task SendScalarAsync(Stream stream, string value, CancellationToken token)
    {
        var seq = await SendHeaderAsync(stream, 1, ("v", 3));
        await WritePacketAsync(stream, seq, Row(value), token);
        await WritePacketAsync(stream, seq + 1, Eof(), token);
    }
    static async Task AuthenticateAsync(Stream stream, CancellationToken token)
    {
        await WritePacketAsync(stream, 0, Greeting(), token);
        _ = await TryReadPacketAsync(stream, token);
        await WritePacketAsync(stream, 2, Ok(), token);
    }
    static string ConnectionString(int port, string application) =>
        $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;" +
        $"Pooling=false;Application Name={application}";

    [Fact]
    public async Task SequentialReaderStreamsRowsBeforeTheServerEndsTheResultAndKeepsTheConnectionUsable()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var twoRowsSent = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendRemaining = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            Assert.Equal(0x03, query![0]);
            Assert.Equal("SELECT id, name FROM t", Encoding.UTF8.GetString(query, 1, query.Length - 1));
            var seq = await SendHeaderAsync(stream, 1, ("id", 3), ("name", 253));
            await WritePacketAsync(stream, seq++, Row("1", "alpha"), guard.Token);
            await WritePacketAsync(stream, seq++, Row("2", "beta"), guard.Token);
            twoRowsSent.TrySetResult(null);
            await sendRemaining.Task.WaitAsync(guard.Token);
            await WritePacketAsync(stream, seq++, Row("3", "gamma"), guard.Token);
            await WritePacketAsync(stream, seq++, Eof(), guard.Token);

            var second = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(second);
            Assert.Equal(0x03, second![0]);
            Assert.Equal("SELECT 2", Encoding.UTF8.GetString(second, 1, second.Length - 1));
            await SendScalarAsync(stream, "2", guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-rows")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id, name FROM t";
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
            await twoRowsSent.Task.WaitAsync(guard.Token);
            Assert.True(reader.HasRows);
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal("alpha", reader.GetString(1));
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(2, reader.GetInt32(0));
            Assert.Equal("beta", reader.GetString(1));
            var third = reader.ReadAsync(guard.Token);
            await Task.Delay(50, guard.Token);
            Assert.False(third.IsCompleted);
            sendRemaining.TrySetResult(null);
            Assert.True(await third);
            Assert.Equal(3, reader.GetInt32(0));
            Assert.Equal("gamma", reader.GetString(1));
            Assert.False(await reader.ReadAsync(guard.Token));
            await reader.CloseAsync();
        }
        using (var next = connection.CreateCommand())
        {
            next.CommandText = "SELECT 2";
            Assert.Equal(2, Convert.ToInt32(await next.ExecuteScalarAsync(guard.Token)));
        }
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task ClosingSequentialReaderDrainsUnreadRowsBeforeTheNextCommand()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            Assert.Equal("SELECT id FROM t", Encoding.UTF8.GetString(query!, 1, query!.Length - 1));
            var seq = await SendHeaderAsync(stream, 1, ("id", 3));
            await WritePacketAsync(stream, seq++, Row("1"), guard.Token);
            await WritePacketAsync(stream, seq++, Row("2"), guard.Token);
            await WritePacketAsync(stream, seq++, Row("3"), guard.Token);
            await WritePacketAsync(stream, seq++, Eof(), guard.Token);
            var next = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(next);
            Assert.Equal("SELECT 1", Encoding.UTF8.GetString(next!, 1, next!.Length - 1));
            await SendScalarAsync(stream, "1", guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-close")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM t";
            var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(1, reader.GetInt32(0));
            await reader.CloseAsync();
        }
        using (var next = connection.CreateCommand())
        {
            next.CommandText = "SELECT 1";
            Assert.Equal(1, Convert.ToInt32(await next.ExecuteScalarAsync(guard.Token)));
        }
        Assert.False(listener.Pending());
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task MidStreamServerErrorMapsToKingbaseExceptionAndBreaksTheConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            var seq = await SendHeaderAsync(stream, 1, ("id", 3));
            await WritePacketAsync(stream, seq++, Row("1"), guard.Token);
            await WritePacketAsync(stream, seq++, Error("42000", "row stream failed"), guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-error")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM t";
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
        Assert.True(await reader.ReadAsync(guard.Token));
        Assert.Equal(1, reader.GetInt32(0));
        var error = await Assert.ThrowsAsync<KingbaseException>(() => reader.ReadAsync(guard.Token));
        Assert.Equal("42000", error.SqlState);
        Assert.Equal(ConnectionState.Broken, connection.State);
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task CancellingSequentialRowReadAbortsAndBreaksTheConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            var seq = await SendHeaderAsync(stream, 1, ("id", 3));
            await WritePacketAsync(stream, seq++, Row("1"), guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-cancel")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM t";
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
        Assert.True(await reader.ReadAsync(guard.Token));
        Assert.Equal(1, reader.GetInt32(0));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(cancel.Token));
        Assert.Equal(ConnectionState.Broken, connection.State);
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task SequentialReaderAdvancesAcrossResultSetsAndDmlAffectedRows()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            Assert.Equal("SELECT a FROM t", Encoding.UTF8.GetString(query!, 1, query!.Length - 1));
            var seq = await SendHeaderAsync(stream, 1, ("a", 3));
            await WritePacketAsync(stream, seq++, Row("10"), guard.Token);
            await WritePacketAsync(stream, seq++, Eof(more: true), guard.Token);
            await WritePacketAsync(stream, seq++, Ok(more: true, affected: 3), guard.Token);
            seq = await SendHeaderAsync(stream, seq, ("b", 3));
            await WritePacketAsync(stream, seq++, Row("20"), guard.Token);
            await WritePacketAsync(stream, seq++, Eof(), guard.Token);
            var next = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(next);
            Assert.Equal("SELECT 9", Encoding.UTF8.GetString(next!, 1, next!.Length - 1));
            await SendScalarAsync(stream, "9", guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-multi")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT a FROM t";
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(10, reader.GetInt32(0));
            Assert.True(await reader.NextResultAsync(guard.Token));
            Assert.Equal(0, reader.FieldCount);
            Assert.False(reader.HasRows);
            Assert.False(await reader.ReadAsync(guard.Token));
            Assert.Equal(3, reader.RecordsAffected);
            Assert.True(await reader.NextResultAsync(guard.Token));
            Assert.True(reader.HasRows);
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(20, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
            Assert.False(await reader.NextResultAsync(guard.Token));
            await reader.CloseAsync();
        }
        using (var next = connection.CreateCommand())
        {
            next.CommandText = "SELECT 9";
            Assert.Equal(9, Convert.ToInt32(await next.ExecuteScalarAsync(guard.Token)));
        }
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task PreparedSequentialReaderStreamsBinaryRows()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var prepare = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(prepare);
            Assert.Equal(0x16, prepare![0]);
            Assert.Equal("SELECT ? AS v", Encoding.UTF8.GetString(prepare, 1, prepare.Length - 1));
            await WritePacketAsync(stream, 1, PrepareResponse(3, parameters: 1, columns: 1), guard.Token);
            await WritePacketAsync(stream, 2, Column("p", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, Column("v", 3), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
            var execute = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(execute);
            Assert.Equal(PgMySqlBinary.BuildExecute(3, new[] { new KingbaseParameter("v", 5) }), execute);
            await WritePacketAsync(stream, 1, new byte[] { 1 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("v", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, new byte[] { 0x00, 0x00, 5, 0, 0, 0 }, guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
            var close = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(close);
            Assert.Equal(new byte[] { 0x19, 3, 0, 0, 0 }, close);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT :v AS v";
        command.Parameters.Add(new KingbaseParameter("v", 5));
        await command.PrepareAsync(guard.Token);
        await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(5, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
            await reader.CloseAsync();
        }
        await command.UnprepareAsync(guard.Token);
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task SequentialReadExceedingCommandTimeoutAbortsAndBreaksTheConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            var seq = await SendHeaderAsync(stream, 1, ("id", 3));
            await WritePacketAsync(stream, seq++, Row("1"), guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-timeout") + ";Command Timeout=1").Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM t";
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
        Assert.True(await reader.ReadAsync(guard.Token));
        Assert.Equal(1, reader.GetInt32(0));
        await Assert.ThrowsAsync<TimeoutException>(() => reader.ReadAsync(guard.Token));
        Assert.Equal(ConnectionState.Broken, connection.State);
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task ClosingSequentialReaderWithCloseConnectionClosesTheConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            var seq = await SendHeaderAsync(stream, 1, ("id", 3));
            await WritePacketAsync(stream, seq++, Row("1"), guard.Token);
            await WritePacketAsync(stream, seq++, Eof(), guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-close-connection")).Build();
        var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM t";
            var reader = await command.ExecuteReaderAsync(
                CommandBehavior.SequentialAccess | CommandBehavior.CloseConnection, guard.Token);
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(1, reader.GetInt32(0));
            await reader.CloseAsync();
        }
        Assert.Equal(ConnectionState.Closed, connection.State);
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task SequentialReaderStreamsLargeBlobBytesBeforeTheRowPacketCompletes()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var blob = Enumerable.Range(0, 300_000).Select(i => (byte)(i % 251)).ToArray();
        const int firstChunk = 32_768;
        var firstChunkSent = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendRest = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            Assert.Equal("SELECT id, payload FROM t", Encoding.UTF8.GetString(query!, 1, query!.Length - 1));
            var seq = await SendHeaderAsync(stream, 1, ("id", 3), ("payload", 252));
            var prefix = new byte[] { 1, (byte)'1' }.Concat(LenEnc(blob.Length)).ToArray();
            var rowLength = prefix.Length + blob.Length;
            await WriteRawPacketHeaderAsync(stream, rowLength, seq, guard.Token);
            await stream.WriteAsync(prefix, guard.Token);
            await stream.WriteAsync(blob.AsMemory(0, firstChunk), guard.Token);
            await stream.FlushAsync(guard.Token);
            firstChunkSent.TrySetResult(null);
            await sendRest.Task.WaitAsync(guard.Token);
            await stream.WriteAsync(blob.AsMemory(firstChunk), guard.Token);
            await stream.FlushAsync(guard.Token);
            await WritePacketAsync(stream, seq + 1, Eof(), guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-blob-fields")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, payload FROM t";
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
        await firstChunkSent.Task.WaitAsync(guard.Token);
        Assert.True(await reader.ReadAsync(guard.Token));
        Assert.Equal(1, reader.GetInt32(0));
        await using (var field = reader.GetStream(1))
        {
            var received = new byte[blob.Length];
            var total = 0;
            while (total < firstChunk)
            {
                var count = await field.ReadAsync(received.AsMemory(total), guard.Token);
                if (count == 0) break;
                total += count;
            }
            Assert.Equal(firstChunk, total);
            Assert.True(received.AsSpan(0, firstChunk).SequenceEqual(blob.AsSpan(0, firstChunk)));
            sendRest.TrySetResult(null);
            while (total < received.Length)
            {
                var count = await field.ReadAsync(received.AsMemory(total), guard.Token);
                if (count == 0) break;
                total += count;
            }
            Assert.Equal(received.Length, total);
            Assert.True(received.AsSpan().SequenceEqual(blob));
        }
        Assert.False(await reader.ReadAsync(guard.Token));
        await reader.CloseAsync();
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task SequentialReaderStreamsLargeJsonTextIncrementallyThroughTextReader()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var expected = "{\"text\":\"" + new string('汉', 20_000) + "\"}";
        var body = Encoding.UTF8.GetBytes(expected);
        var firstChunk = 8_193;
        var firstChunkSent = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendRest = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            Assert.Equal("SELECT id, body FROM t", Encoding.UTF8.GetString(query!, 1, query!.Length - 1));
            var seq = await SendHeaderAsync(stream, 1, ("id", 3), ("body", 245));
            var prefix = new byte[] { 1, (byte)'1' }.Concat(LenEnc(body.Length)).ToArray();
            await WriteRawPacketHeaderAsync(stream, prefix.Length + body.Length, seq, guard.Token);
            await stream.WriteAsync(prefix, guard.Token);
            await stream.WriteAsync(body.AsMemory(0, firstChunk), guard.Token);
            await stream.FlushAsync(guard.Token);
            firstChunkSent.TrySetResult(null);
            await sendRest.Task.WaitAsync(guard.Token);
            await stream.WriteAsync(body.AsMemory(firstChunk), guard.Token);
            await stream.FlushAsync(guard.Token);
            await WritePacketAsync(stream, seq + 1, Eof(), guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-json-fields")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, body FROM t";
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
        await firstChunkSent.Task.WaitAsync(guard.Token);
        Assert.True(await reader.ReadAsync(guard.Token));
        Assert.Equal(1, reader.GetInt32(0));
        using (var text = reader.GetTextReader(1))
        {
            var result = new StringBuilder();
            var buffer = new char[512];
            while (result.Length < 200)
            {
                var count = await text.ReadAsync(buffer, 0, buffer.Length);
                Assert.True(count > 0);
                result.Append(buffer, 0, count);
            }
            Assert.Equal(expected.Substring(0, result.Length), result.ToString());
            sendRest.TrySetResult(null);
            while (true)
            {
                var count = await text.ReadAsync(buffer, 0, buffer.Length);
                if (count == 0) break;
                result.Append(buffer, 0, count);
            }
            Assert.Equal(expected, result.ToString());
        }
        Assert.False(await reader.ReadAsync(guard.Token));
        await reader.CloseAsync();
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task SequentialReaderSupportsFieldOffsetsForBytesAndChars()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            var seq = await SendHeaderAsync(stream, 1, ("s", 252), ("t", 253));
            await WritePacketAsync(stream, seq++, Row("héllo", "abcdef"), guard.Token);
            await WritePacketAsync(stream, seq++, Eof(), guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-field-offsets")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT s, t FROM x";
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
        Assert.True(await reader.ReadAsync(guard.Token));
        Assert.Equal(6, reader.GetBytes(0, 0, null, 0, 0));
        var bytes = new byte[2];
        Assert.Equal(2, reader.GetBytes(0, 1, bytes, 0, 2));
        Assert.Equal(new byte[] { 0xC3, 0xA9 }, bytes);
        Assert.Throws<InvalidOperationException>(() => reader.GetBytes(0, 0, new byte[1], 0, 1));
        Assert.Equal(6, reader.GetChars(1, 0, null, 0, 0));
        var chars = new char[2];
        Assert.Equal(2, reader.GetChars(1, 2, chars, 0, 2));
        Assert.Equal("cd", new string(chars));
        Assert.Throws<InvalidOperationException>(() => reader.GetChars(1, 0, new char[1], 0, 1));
        Assert.False(await reader.ReadAsync(guard.Token));
        await reader.CloseAsync();
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task TruncatedFieldPayloadThrowsAndBreaksTheConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            var seq = await SendHeaderAsync(stream, 1, ("s", 253));
            await WriteRawPacketHeaderAsync(stream, 10, seq, guard.Token);
            await stream.WriteAsync(new byte[] { 10, (byte)'a', (byte)'b', (byte)'c' }, guard.Token);
            await stream.FlushAsync(guard.Token);
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-truncated-field")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT s FROM t";
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
        Assert.True(await reader.ReadAsync(guard.Token));
        await Assert.ThrowsAsync<IOException>(() => reader.GetFieldValueAsync<string>(0, guard.Token));
        Assert.Equal(ConnectionState.Broken, connection.State);
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task SequentialReaderStreamsInputOnlyStoredProcedureRows()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            Assert.Equal(0x03, query![0]);
            Assert.Equal("CALL app_proc(5)", Encoding.UTF8.GetString(query, 1, query.Length - 1));
            var seq = await SendHeaderAsync(stream, 1, ("v", 3));
            await WritePacketAsync(stream, seq++, Row("42"), guard.Token);
            await WritePacketAsync(stream, seq++, Eof(), guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-procedure")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "app_proc";
        command.Parameters.AddWithValue("x", 5);
        await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(42, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
            await reader.CloseAsync();
        }
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task SequentialReaderStreamsFieldAcrossMultipleSixteenMegabytePackets()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        const int blobLength = 17_000_000;
        const int firstPacket = 0xFFFFFF;
        var blob = new byte[blobLength];
        for (var i = 0; i < blob.Length; i++) blob[i] = (byte)(i % 251);
        var prefix = new byte[] { 1, (byte)'1' }.Concat(LenEnc(blobLength)).ToArray();
        var firstBlob = firstPacket - prefix.Length;
        var allowSecondPacket = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            var seq = await SendHeaderAsync(stream, 1, ("id", 3), ("payload", 252));
            await WriteRawPacketHeaderAsync(stream, firstPacket, seq, guard.Token);
            await stream.WriteAsync(prefix, guard.Token);
            await stream.WriteAsync(blob.AsMemory(0, firstBlob), guard.Token);
            await stream.FlushAsync(guard.Token);
            await allowSecondPacket.Task.WaitAsync(guard.Token);
            var secondLength = prefix.Length + blob.Length - firstPacket;
            await WriteRawPacketHeaderAsync(stream, secondLength, seq + 1, guard.Token);
            await stream.WriteAsync(blob.AsMemory(firstBlob, blob.Length - firstBlob), guard.Token);
            await stream.FlushAsync(guard.Token);
            await WritePacketAsync(stream, seq + 2, Eof(), guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-multipacket")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, payload FROM t";
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
        Assert.True(await reader.ReadAsync(guard.Token));
        Assert.Equal(1, reader.GetInt32(0));
        using (var field = reader.GetStream(1))
        {
            var buffer = new byte[65_536];
            var total = 0;
            while (total < 1_000_000)
            {
                var count = await field.ReadAsync(buffer, 0, buffer.Length, guard.Token);
                Assert.True(count > 0);
                for (var i = 0; i < count; i++) Assert.Equal((byte)((total + i) % 251), buffer[i]);
                total += count;
            }
            allowSecondPacket.TrySetResult(null);
            while (true)
            {
                var count = await field.ReadAsync(buffer, 0, buffer.Length, guard.Token);
                if (count == 0) break;
                for (var i = 0; i < count; i++) Assert.Equal((byte)((total + i) % 251), buffer[i]);
                total += count;
            }
            Assert.Equal(blobLength, total);
        }
        Assert.False(await reader.ReadAsync(guard.Token));
        await reader.CloseAsync();
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task RowPacketWithWrongSequenceThrowsAndBreaksTheConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var query = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(query);
            var seq = await SendHeaderAsync(stream, 1, ("s", 253));
            await WriteRawPacketHeaderAsync(stream, 2, seq + 1, guard.Token);
            await stream.WriteAsync(new byte[] { 1, (byte)'x' }, guard.Token);
            await stream.FlushAsync(guard.Token);
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-bad-sequence")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT s FROM t";
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
        await Assert.ThrowsAsync<IOException>(() => reader.ReadAsync(guard.Token));
        Assert.Equal(ConnectionState.Broken, connection.State);
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task ConcurrentSequentialReadersDecodeIndependentRowStreams()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        const int clients = 4;
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var handlers = new List<Task>();
        var accepting = Task.Run(async () =>
        {
            for (var i = 0; i < clients; i++)
            {
                var socket = await listener.AcceptTcpClientAsync(guard.Token);
                handlers.Add(Task.Run(async () =>
                {
                    using (socket)
                    using (var stream = socket.GetStream())
                    {
                        await AuthenticateAsync(stream, guard.Token);
                        while (true)
                        {
                            var query = await TryReadPacketAsync(stream, guard.Token);
                            if (query is null) break;
                            if (query[0] == 0x1F) { await WritePacketAsync(stream, 1, Ok(), guard.Token); continue; }
                            Assert.Equal(0x03, query[0]);
                            Assert.Equal("SELECT id FROM t", Encoding.UTF8.GetString(query, 1, query.Length - 1));
                            var seq = await SendHeaderAsync(stream, 1, ("id", 3));
                            for (var row = 1; row <= 5; row++) await WritePacketAsync(stream, seq++, Row(row.ToString()), guard.Token);
                            await WritePacketAsync(stream, seq++, Eof(), guard.Token);
                        }
                    }
                }, guard.Token));
            }
        }, guard.Token);
        var peer = Task.Run(async () => { await accepting; await Task.WhenAll(handlers); }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-concurrent")).Build();
        var work = Enumerable.Range(0, clients).Select(async _ =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
            for (var iteration = 0; iteration < 5; iteration++)
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT id FROM t";
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
                var sum = 0;
                while (await reader.ReadAsync(guard.Token)) sum += reader.GetInt32(0);
                Assert.Equal(15, sum);
                await reader.CloseAsync();
            }
            await connection.CloseAsync();
        });
        await Task.WhenAll(work).WaitAsync(guard.Token);
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task SequentialBatchExecutesAndStreamsCommandsOnDemand()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var firstRowRead = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var first = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(first);
            Assert.Equal("SELECT id FROM t", Encoding.UTF8.GetString(first!, 1, first.Length - 1));
            var seq = await SendHeaderAsync(stream, 1, ("id", 3));
            await WritePacketAsync(stream, seq++, Row("7"), guard.Token);
            await firstRowRead.Task.WaitAsync(guard.Token);
            await WritePacketAsync(stream, seq++, Eof(), guard.Token);
            var second = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(second);
            Assert.Equal("UPDATE t SET x=1", Encoding.UTF8.GetString(second!, 1, second.Length - 1));
            await WritePacketAsync(stream, 1, Ok(affected: 3), guard.Token);
            var third = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(third);
            Assert.Equal("SELECT 8", Encoding.UTF8.GetString(third!, 1, third.Length - 1));
            await SendScalarAsync(stream, "8", guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-batch")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var batch = connection.CreateBatch();
        batch.BatchCommands.Add(new KingbaseBatchCommand("SELECT id FROM t"));
        batch.BatchCommands.Add(new KingbaseBatchCommand("UPDATE t SET x=1"));
        var third = batch.CreateBatchCommand();
        third.CommandText = "SELECT :v";
        third.Parameters.Add(new KingbaseParameter("v", 8));
        batch.BatchCommands.Add(third);
        await using (var reader = await batch.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(7, reader.GetInt32(0));
            firstRowRead.TrySetResult(null);
            Assert.False(await reader.ReadAsync(guard.Token));
            Assert.True(await reader.NextResultAsync(guard.Token));
            Assert.False(await reader.ReadAsync(guard.Token));
            Assert.True(await reader.NextResultAsync(guard.Token));
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(8, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
            Assert.False(await reader.NextResultAsync(guard.Token));
            Assert.Equal(3, reader.RecordsAffected);
        }
        Assert.Equal(KingbaseBatchCommandStatus.Succeeded, batch.BatchCommands[0].ExecutionStatus);
        Assert.Equal(-1, batch.BatchCommands[0].Affected);
        Assert.Equal(KingbaseBatchCommandStatus.Succeeded, batch.BatchCommands[1].ExecutionStatus);
        Assert.Equal(3, batch.BatchCommands[1].Affected);
        Assert.Equal(KingbaseBatchCommandStatus.Succeeded, batch.BatchCommands[2].ExecutionStatus);
        Assert.Equal(-1, batch.BatchCommands[2].Affected);
        Assert.Null(batch.FailedCommandIndex);
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task SequentialBatchServerFailureMarksItemAndKeepsConnectionUsable()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var first = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(first);
            Assert.Equal("SELECT id FROM t", Encoding.UTF8.GetString(first!, 1, first.Length - 1));
            await SendScalarAsync(stream, "7", guard.Token);
            var second = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(second);
            Assert.Equal("INSERT bad", Encoding.UTF8.GetString(second!, 1, second.Length - 1));
            await WritePacketAsync(stream, 1, Error("23000", "Duplicate entry"), guard.Token);
            var next = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(next);
            Assert.Equal("SELECT 1", Encoding.UTF8.GetString(next!, 1, next.Length - 1));
            await SendScalarAsync(stream, "1", guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-batch-failure")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var batch = connection.CreateBatch();
        batch.BatchCommands.Add(new KingbaseBatchCommand("SELECT id FROM t"));
        batch.BatchCommands.Add(new KingbaseBatchCommand("INSERT bad"));
        KingbaseException? error;
        await using (var reader = await batch.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(7, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
            error = await Assert.ThrowsAsync<KingbaseException>(() => reader.NextResultAsync(guard.Token));
        }
        Assert.Equal("23000", error.SqlState);
        Assert.Equal(1, batch.FailedCommandIndex);
        Assert.Equal(KingbaseBatchCommandStatus.Succeeded, batch.BatchCommands[0].ExecutionStatus);
        Assert.Equal(KingbaseBatchCommandStatus.Failed, batch.BatchCommands[1].ExecutionStatus);
        Assert.Equal(ConnectionState.Open, connection.State);
        using var next = connection.CreateCommand();
        next.CommandText = "SELECT 1";
        Assert.Equal(1, Convert.ToInt32(await next.ExecuteScalarAsync(guard.Token)));
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task SequentialProcedureStreamsRowsAndMapsOutputParameters()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var prelude = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(prelude);
            Assert.Equal("SET @kb_param_1 = 5", Encoding.UTF8.GetString(prelude!, 1, prelude.Length - 1));
            await WritePacketAsync(stream, 1, Ok(), guard.Token);
            var call = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(call);
            Assert.Equal("CALL proc_io(2, @kb_param_1, @kb_param_2)", Encoding.UTF8.GetString(call!, 1, call.Length - 1));
            await SendScalarAsync(stream, "7", guard.Token);
            var output = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(output);
            Assert.Equal("SELECT @kb_param_1 AS `b`, @kb_param_2 AS `c`", Encoding.UTF8.GetString(output!, 1, output.Length - 1));
            await WritePacketAsync(stream, 1, new byte[] { 2 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("b", 3), guard.Token);
            await WritePacketAsync(stream, 3, Column("c", 15), guard.Token);
            await WritePacketAsync(stream, 4, Eof(), guard.Token);
            await WritePacketAsync(stream, 5, Row("6", "done"), guard.Token);
            await WritePacketAsync(stream, 6, Eof(), guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-proc-outputs")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "proc_io";
        var inout = new KingbaseParameter("b", 5) { Direction = ParameterDirection.InputOutput };
        var output = new KingbaseParameter("c", null) { Direction = ParameterDirection.Output };
        command.Parameters.Add(new KingbaseParameter("a", 2));
        command.Parameters.Add(inout);
        command.Parameters.Add(output);
        await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(7, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
            Assert.False(await reader.NextResultAsync(guard.Token));
            Assert.Equal(6, Convert.ToInt32(inout.Value));
            Assert.Equal("done", output.Value);
        }
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task ClosingStreamingProcedureReaderEarlyMapsOutputsAndLeavesConnectionUsable()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            var prelude = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(prelude);
            Assert.Equal("SET @kb_param_1 = 5", Encoding.UTF8.GetString(prelude!, 1, prelude.Length - 1));
            await WritePacketAsync(stream, 1, Ok(), guard.Token);
            var call = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(call);
            Assert.Equal("CALL proc_io(2, @kb_param_1, @kb_param_2)", Encoding.UTF8.GetString(call!, 1, call.Length - 1));
            await SendScalarAsync(stream, "7", guard.Token);
            var output = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(output);
            Assert.Equal("SELECT @kb_param_1 AS `b`, @kb_param_2 AS `c`", Encoding.UTF8.GetString(output!, 1, output.Length - 1));
            await WritePacketAsync(stream, 1, new byte[] { 2 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("b", 3), guard.Token);
            await WritePacketAsync(stream, 3, Column("c", 15), guard.Token);
            await WritePacketAsync(stream, 4, Eof(), guard.Token);
            await WritePacketAsync(stream, 5, Row("6", "done"), guard.Token);
            await WritePacketAsync(stream, 6, Eof(), guard.Token);
            var next = await TryReadPacketAsync(stream, guard.Token);
            Assert.NotNull(next);
            Assert.Equal("SELECT 3", Encoding.UTF8.GetString(next!, 1, next.Length - 1));
            await SendScalarAsync(stream, "3", guard.Token);
            Assert.Null(await TryReadPacketAsync(stream, guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-streaming-proc-early-close")).Build();
        await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
        using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "proc_io";
        var inout = new KingbaseParameter("b", 5) { Direction = ParameterDirection.InputOutput };
        var output = new KingbaseParameter("c", null) { Direction = ParameterDirection.Output };
        command.Parameters.Add(new KingbaseParameter("a", 2));
        command.Parameters.Add(inout);
        command.Parameters.Add(output);
        await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(7, reader.GetInt32(0));
            await reader.CloseAsync();
        }
        Assert.Equal(6, Convert.ToInt32(inout.Value));
        Assert.Equal("done", output.Value);
        using var next = connection.CreateCommand();
        next.CommandText = "SELECT 3";
        Assert.Equal(3, Convert.ToInt32(await next.ExecuteScalarAsync(guard.Token)));
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task PooledConcurrentSequentialReadersStressReuseAndRefill()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var handlers = new List<Task>();
        var acceptStop = new CancellationTokenSource();
        var accepting = Task.Run(async () =>
        {
            while (!acceptStop.IsCancellationRequested)
            {
                TcpClient socket;
                try { socket = await listener.AcceptTcpClientAsync(acceptStop.Token); }
                catch (OperationCanceledException) { break; }
                var handler = Task.Run(async () =>
                {
                    using (socket)
                    using (var stream = socket.GetStream())
                    {
                        await AuthenticateAsync(stream, guard.Token);
                        while (true)
                        {
                            var packet = await TryReadPacketAsync(stream, guard.Token);
                            if (packet is null) break;
                            if (packet[0] == 0x1F) { await WritePacketAsync(stream, 1, Ok(), guard.Token); continue; }
                            Assert.Equal(0x03, packet[0]);
                            var sql = Encoding.UTF8.GetString(packet, 1, packet.Length - 1);
                            if (sql == "SELECT 1") await SendScalarAsync(stream, "1", guard.Token);
                            else
                            {
                                Assert.Equal("SELECT v FROM t", sql);
                                var seq = await SendHeaderAsync(stream, 1, ("v", 3));
                                await WritePacketAsync(stream, seq++, Row("1"), guard.Token);
                                await WritePacketAsync(stream, seq++, Row("2"), guard.Token);
                                await WritePacketAsync(stream, seq++, Row("3"), guard.Token);
                                await WritePacketAsync(stream, seq++, Eof(), guard.Token);
                            }
                        }
                    }
                }, guard.Token);
                lock (handlers) handlers.Add(handler);
            }
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(
            ConnectionString(port, "mysql-streaming-pool-stress").Replace(
                "Pooling=false", "Pooling=true;Min Pool Size=2;Max Pool Size=4")).Build();
        var work = Enumerable.Range(0, 8).Select(async _ =>
        {
            for (var iteration = 0; iteration < 4; iteration++)
            {
                await using var connection = await dataSource.OpenConnectionAsync(guard.Token);
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT v FROM t";
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, guard.Token);
                var sum = 0;
                var count = 0;
                while (await reader.ReadAsync(guard.Token)) { sum += reader.GetInt32(0); count++; }
                Assert.Equal(3, count);
                Assert.Equal(6, sum);
                await reader.CloseAsync();
                await connection.CloseAsync();
            }
        });
        await Task.WhenAll(work).WaitAsync(guard.Token);
        dataSource.ClearPool();
        acceptStop.Cancel();
        await accepting.WaitAsync(guard.Token);
        Task[] pending;
        lock (handlers) pending = handlers.ToArray();
        await Task.WhenAll(pending).WaitAsync(guard.Token);
        acceptStop.Dispose();
    }
}
