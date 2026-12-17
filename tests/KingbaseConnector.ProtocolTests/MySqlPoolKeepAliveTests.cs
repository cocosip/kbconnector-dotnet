using System.Net;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E175: native MySQL pool-idle Keep Alive probes and retires dead idle sessions.</summary>
public sealed class MySqlPoolKeepAliveTests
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
    static byte[] Ok() => new byte[] { 0, 0, 0, 2, 0, 0, 0 };
    static byte[] Error() => new byte[] { 0xFF, 0x51, 0x04, (byte)'#', (byte)'H', (byte)'Y', (byte)'0', (byte)'0', (byte)'0' }
        .Concat(Encoding.UTF8.GetBytes("pool probe failed")).ToArray();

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
    static async Task<byte[]?> TryReadPacketAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        var offset = 0;
        while (offset < header.Length)
        {
            var read = await stream.ReadAsync(header, offset, header.Length - offset, token);
            if (read == 0) return null;
            offset += read;
        }
        var length = header[0] | (header[1] << 8) | (header[2] << 16);
        var payload = new byte[length];
        await ReadExactAsync(stream, payload, token);
        return payload;
    }
    static async Task AuthenticateAsync(Stream stream, CancellationToken token)
    {
        await WritePacketAsync(stream, 0, Greeting(), token);
        _ = await ReadPacketAsync(stream, token);
        await WritePacketAsync(stream, 2, Ok(), token);
    }
    static string ConnectionString(int port, string application) =>
        $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;" +
        $"Pooling=true;Max Pool Size=1;Keep Alive=1;Application Name={application}";

    [Fact]
    public async Task HealthyIdlePoolHeartbeatKeepsTheSameSocketForTheNextRent()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var probed = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queries = 0;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            while (true)
            {
                var packet = await TryReadPacketAsync(stream, guard.Token);
                if (packet is null) break;
                if (packet[0] == 0x1F) { await WritePacketAsync(stream, 1, Ok(), guard.Token); continue; }
                Assert.Equal(0x03, packet[0]);
                var sql = Encoding.UTF8.GetString(packet, 1, packet.Length - 1);
                if (sql == "SELECT 1")
                {
                    queries++;
                    await SendScalarAsync(stream, "1", guard.Token);
                    if (queries == 1) probed.TrySetResult(null);
                }
                else if (sql == "SELECT 2") await SendScalarAsync(stream, "2", guard.Token);
                else throw new InvalidOperationException("unexpected MySQL query");
            }
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-pool-heartbeat-ok")).Build();
        await using (var first = await dataSource.OpenConnectionAsync(guard.Token)) await first.CloseAsync();
        await probed.Task.WaitAsync(guard.Token);
        await using (var second = await dataSource.OpenConnectionAsync(guard.Token))
        {
            using var command = second.CreateCommand();
            command.CommandText = "SELECT 2";
            Assert.Equal(2, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
            await second.CloseAsync();
        }
        Assert.False(listener.Pending());
        dataSource.ClearPool();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task FailedIdlePoolHeartbeatDisposesTheSocketAndNextRentOpensFreshSession()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var retired = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = Task.Run(async () =>
        {
            using (var socket = await listener.AcceptTcpClientAsync(guard.Token))
            using (var stream = socket.GetStream())
            {
                await AuthenticateAsync(stream, guard.Token);
                var reset = await ReadPacketAsync(stream, guard.Token);
                Assert.Equal(new byte[] { 0x1F }, reset);
                await WritePacketAsync(stream, 1, Error(), guard.Token);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
                retired.TrySetResult(null);
            }
            using (var socket = await listener.AcceptTcpClientAsync(guard.Token))
            using (var stream = socket.GetStream())
            {
                await AuthenticateAsync(stream, guard.Token);
                var query = await ReadPacketAsync(stream, guard.Token);
                Assert.Equal("SELECT 2", Encoding.UTF8.GetString(query, 1, query.Length - 1));
                await SendScalarAsync(stream, "2", guard.Token);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-pool-heartbeat-fail")).Build();
        await using (var first = await dataSource.OpenConnectionAsync(guard.Token)) await first.CloseAsync();
        await retired.Task.WaitAsync(guard.Token);
        await using (var second = await dataSource.OpenConnectionAsync(guard.Token))
        {
            using var command = second.CreateCommand();
            command.CommandText = "SELECT 2";
            Assert.Equal(2, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
            await second.CloseAsync();
        }
        dataSource.ClearPool();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task RentDuringAnInFlightIdleProbeWaitsForTheProbeThenReusesTheSameSocket()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var probeStarted = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReset = false;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await AuthenticateAsync(stream, guard.Token);
            while (true)
            {
                var packet = await TryReadPacketAsync(stream, guard.Token);
                if (packet is null) break;
                if (packet[0] == 0x1F)
                {
                    if (!firstReset) { firstReset = true; probeStarted.TrySetResult(null); await Task.Delay(150, guard.Token); }
                    await WritePacketAsync(stream, 1, Ok(), guard.Token);
                    continue;
                }
                Assert.Equal(0x03, packet[0]);
                var sql = Encoding.UTF8.GetString(packet, 1, packet.Length - 1);
                if (sql == "SELECT 1") await SendScalarAsync(stream, "1", guard.Token);
                else if (sql == "SELECT 2") await SendScalarAsync(stream, "2", guard.Token);
                else throw new InvalidOperationException("unexpected MySQL query");
            }
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(ConnectionString(port, "mysql-pool-heartbeat-race")).Build();
        await using (var first = await dataSource.OpenConnectionAsync(guard.Token)) await first.CloseAsync();
        await probeStarted.Task.WaitAsync(guard.Token);
        var opening = dataSource.OpenConnectionAsync(guard.Token);
        await using (var second = await opening)
        {
            using var command = second.CreateCommand();
            command.CommandText = "SELECT 2";
            Assert.Equal(2, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
            Assert.False(listener.Pending());
            await second.CloseAsync();
        }
        dataSource.ClearPool();
        await peer.WaitAsync(guard.Token);
    }
}
