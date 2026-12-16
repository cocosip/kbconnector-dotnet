using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E161: sequential native MySQL batch execution over one native session.</summary>
public sealed class MySqlPublicBatchTests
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
    static byte[] Ok(int affected) => new byte[] { 0, (byte)affected, 0, 0, 0, 0, 0 };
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
    public async Task BatchExecutesCommandsSequentiallyAndReportsStatuses()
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
            var update = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("UPDATE t SET x=1", Encoding.UTF8.GetString(update, 1, update.Length - 1));
            await WritePacketAsync(stream, 1, Ok(2), guard.Token);
            var select = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("SELECT 5", Encoding.UTF8.GetString(select, 1, select.Length - 1));
            await WritePacketAsync(stream, 1, new byte[] { 1 }, guard.Token);
            await WritePacketAsync(stream, 2, Column("v", 3), guard.Token);
            await WritePacketAsync(stream, 3, Eof(), guard.Token);
            await WritePacketAsync(stream, 4, Row("5"), guard.Token);
            await WritePacketAsync(stream, 5, Eof(), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;Pooling=false");
        await connection.OpenAsync(guard.Token);
        using var batch = connection.CreateBatch();
        batch.BatchCommands.Add(new KingbaseBatchCommand("UPDATE t SET x=1"));
        var second = batch.CreateBatchCommand();
        second.CommandText = "SELECT :v";
        second.Parameters.Add(new KingbaseParameter("v", 5));
        batch.BatchCommands.Add(second);
        using (var reader = await batch.ExecuteReaderAsync(guard.Token))
        {
            Assert.Equal(2, reader.RecordsAffected);
            Assert.True(await reader.NextResultAsync(guard.Token));
            Assert.True(await reader.ReadAsync(guard.Token));
            Assert.Equal(5, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        Assert.Equal(2, batch.BatchCommands[0].Affected);
        Assert.Equal(-1, batch.BatchCommands[1].Affected);
        Assert.Equal(KingbaseBatchCommandStatus.Succeeded, batch.BatchCommands[0].ExecutionStatus);
        Assert.Equal(KingbaseBatchCommandStatus.Succeeded, batch.BatchCommands[1].ExecutionStatus);
        Assert.Null(batch.FailedCommandIndex);
        await connection.CloseAsync();
        await peer;
    }

    [Fact]
    public async Task BatchServerFailureMarksFailedItemAndKeepsConnectionUsable()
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
            var update = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("UPDATE t SET x=1", Encoding.UTF8.GetString(update, 1, update.Length - 1));
            await WritePacketAsync(stream, 1, Ok(2), guard.Token);
            var insert = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("INSERT bad", Encoding.UTF8.GetString(insert, 1, insert.Length - 1));
            var error = new byte[] { 0xFF, 0x26, 0x04, (byte)'#' }
                .Concat(Encoding.ASCII.GetBytes("23000Duplicate entry")).ToArray();
            await WritePacketAsync(stream, 1, error, guard.Token);
            var select = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal("SELECT 1", Encoding.UTF8.GetString(select, 1, select.Length - 1));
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
        using var batch = connection.CreateBatch();
        batch.BatchCommands.Add(new KingbaseBatchCommand("UPDATE t SET x=1"));
        batch.BatchCommands.Add(new KingbaseBatchCommand("INSERT bad"));
        var error = await Assert.ThrowsAsync<KingbaseException>(() => batch.ExecuteReaderAsync(guard.Token));
        Assert.Equal("23000", error.SqlState);
        Assert.Equal("Duplicate entry", error.MessageText);
        Assert.Equal(1, batch.FailedCommandIndex);
        Assert.Equal(2, batch.BatchCommands[0].Affected);
        Assert.Equal(KingbaseBatchCommandStatus.Succeeded, batch.BatchCommands[0].ExecutionStatus);
        Assert.Equal(-1, batch.BatchCommands[1].Affected);
        Assert.Equal(KingbaseBatchCommandStatus.Failed, batch.BatchCommands[1].ExecutionStatus);
        Assert.Equal(ConnectionState.Open, connection.State);
        using var next = connection.CreateCommand();
        next.CommandText = "SELECT 1";
        Assert.Equal(1, Convert.ToInt32(await next.ExecuteScalarAsync(guard.Token)));
        await connection.CloseAsync();
        await peer;
    }
}
