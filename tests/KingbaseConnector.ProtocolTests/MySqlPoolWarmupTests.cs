using System.Net;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E174: native MySQL DataSource warms its private pool to Minimum Pool Size without exceeding capacity.</summary>
public sealed class MySqlPoolWarmupTests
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

    static async Task HandleAsync(TcpClient socket, Action authenticated, CancellationToken token)
    {
        using (socket)
        using (var stream = socket.GetStream())
        {
            await WritePacketAsync(stream, 0, Greeting(), token);
            _ = await ReadPacketAsync(stream, token);
            await WritePacketAsync(stream, 2, Ok(), token);
            authenticated();
            while (true)
            {
                byte[]? packet;
                try { packet = await ReadPacketAsync(stream, token); }
                catch (IOException) { break; }
                if (packet.Length == 0) break;
                if (packet[0] == 0x1F) { await WritePacketAsync(stream, 1, Ok(), token); continue; }
                Assert.Equal(0x03, packet[0]);
                var sql = Encoding.UTF8.GetString(packet, 1, packet.Length - 1);
                if (sql == "SELECT 1") await SendScalarAsync(stream, "1", token);
                else if (sql == "SELECT 2") await SendScalarAsync(stream, "2", token);
                else throw new InvalidOperationException("unexpected MySQL query");
            }
        }
    }

    [Fact]
    public async Task DataSourceWarmsMinimumPoolAndRentReusesAPrefilledSession()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var warmed = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var authenticated = 0;
        var handlers = new List<Task>();
        var accepting = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                var socket = await listener.AcceptTcpClientAsync(guard.Token);
                handlers.Add(Task.Run(() => HandleAsync(socket, () =>
                {
                    if (Interlocked.Increment(ref authenticated) == 2) warmed.TrySetResult(null);
                }, guard.Token), guard.Token));
            }
        }, guard.Token);
        async Task PeerAsync() { await accepting; await Task.WhenAll(handlers); }
        var peer = PeerAsync();

        using var dataSource = new KingbaseDataSourceBuilder(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;" +
            "Pooling=true;Max Pool Size=2;Minimum Pool Size=2;Application Name=mysql-warmup-test").Build();
        await warmed.Task.WaitAsync(guard.Token);
        await using (var connection = await dataSource.OpenConnectionAsync(guard.Token))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 2";
            Assert.Equal(2, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
            Assert.False(listener.Pending());
            await connection.CloseAsync();
        }
        Assert.False(listener.Pending());
        dataSource.ClearPool();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task ClearDuringWarmupDisposesTheLateSessionInsteadOfAddingItToThePool()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var authSeen = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAuth = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await WritePacketAsync(stream, 0, Greeting(), guard.Token);
            _ = await ReadPacketAsync(stream, guard.Token);
            authSeen.TrySetResult(null);
            await releaseAuth.Task.WaitAsync(guard.Token);
            await WritePacketAsync(stream, 2, Ok(), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;" +
            "Pooling=true;Max Pool Size=1;Minimum Pool Size=1;Application Name=mysql-warmup-clear-test").Build();
        await authSeen.Task.WaitAsync(guard.Token);
        dataSource.ClearPool();
        releaseAuth.TrySetResult(null);
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task RentRefillsMinimumIdleSessionWhileThePrefilledLeaseIsActive()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var firstReady = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var authenticated = 0;
        var handlers = new List<Task>();
        using var acceptStop = new CancellationTokenSource();
        var accepting = Task.Run(async () =>
        {
            while (!acceptStop.IsCancellationRequested)
            {
                TcpClient socket;
                try { socket = await listener.AcceptTcpClientAsync(acceptStop.Token); }
                catch (OperationCanceledException) { break; }
                var handler = Task.Run(() => HandleAsync(socket, () =>
                {
                    var count = Interlocked.Increment(ref authenticated);
                    if (count == 1) firstReady.TrySetResult(null);
                    else if (count == 2) secondReady.TrySetResult(null);
                }, guard.Token), guard.Token);
                lock (handlers) handlers.Add(handler);
            }
        }, guard.Token);
        using var dataSource = new KingbaseDataSourceBuilder(
            $"Host=127.0.0.1;Port={port};Database=appdb;Username=user;Password=secret;Wire Protocol=MySql;SSL Mode=Disable;Timeout=5;" +
            "Pooling=true;Max Pool Size=2;Minimum Pool Size=1;Application Name=mysql-warmup-refill-test").Build();
        await firstReady.Task.WaitAsync(guard.Token);
        await using (var first = await dataSource.OpenConnectionAsync(guard.Token))
        {
            await secondReady.Task.WaitAsync(guard.Token);
            await using (var second = await dataSource.OpenConnectionAsync(guard.Token))
            {
                using var command = second.CreateCommand();
                command.CommandText = "SELECT 2";
                Assert.Equal(2, Convert.ToInt32(await command.ExecuteScalarAsync(guard.Token)));
                Assert.False(listener.Pending());
                await second.CloseAsync();
            }
            await first.CloseAsync();
        }
        dataSource.ClearPool();
        acceptStop.Cancel();
        await accepting.WaitAsync(guard.Token);
        Task[] pending;
        lock (handlers) pending = handlers.ToArray();
        await Task.WhenAll(pending).WaitAsync(guard.Token);
    }
}
