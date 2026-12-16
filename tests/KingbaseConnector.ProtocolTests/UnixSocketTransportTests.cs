using System.Globalization;
using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>C14: Unix-domain socket transport, naming, TLS guard, cancellation and a full session.</summary>
public sealed class UnixSocketTransportTests
{
    sealed class UnixListener : IDisposable
    {
        internal const int Port = 6543;
        readonly Socket _listener;
        internal UnixListener(string prefix = ".s.KINGBASE.")
        {
            DirectoryPath = Path.Combine(Path.GetTempPath(), "kbux-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(DirectoryPath);
            SocketPath = Path.Combine(DirectoryPath, prefix + Port.ToString(CultureInfo.InvariantCulture));
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
            _listener.Listen(4);
        }
        internal string DirectoryPath { get; }
        internal string SocketPath { get; }
        internal Task<Socket> AcceptAsync(CancellationToken token) => _listener.AcceptAsync(token).AsTask();
        public void Dispose()
        {
            try { _listener.Dispose(); } catch { }
            try { File.Delete(SocketPath); } catch { }
            try { Directory.Delete(DirectoryPath); } catch { }
        }
    }

    [Fact]
    public async Task ConnectUsesTheKingbaseSocketNameAndRoundTripsBytes()
    {
        using var listener = new UnixListener();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        Assert.True(Path.IsPathFullyQualified(listener.SocketPath));
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptAsync(guard.Token);
            using var stream = new NetworkStream(socket, ownsSocket: true);
            var input = new byte[3];
            await stream.ReadExactlyAsync(input, guard.Token);
            Assert.Equal(new byte[] { 1, 2, 3 }, input);
            await stream.WriteAsync(new byte[] { 9, 8 }, guard.Token);
        }, guard.Token);
        using (var transport = await PgTransport.ConnectAsync(listener.DirectoryPath, UnixListener.Port, KingbaseSslMode.Disable, guard.Token))
        {
            var stream = transport.Stream;
            await stream.WriteAsync(new byte[] { 1, 2, 3 }, guard.Token);
            var reply = new byte[2];
            await stream.ReadExactlyAsync(reply, guard.Token);
            Assert.Equal(new byte[] { 9, 8 }, reply);
        }
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task ConnectFallsBackToThePostgresSocketName()
    {
        using var listener = new UnixListener(".s.PGSQL.");
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptAsync(guard.Token);
            using var stream = new NetworkStream(socket, ownsSocket: true);
            await stream.WriteAsync(new byte[] { 7 }, guard.Token);
        }, guard.Token);
        using (var transport = await PgTransport.ConnectAsync(listener.DirectoryPath, UnixListener.Port, KingbaseSslMode.Disable, guard.Token))
        {
            var reply = new byte[1];
            await transport.Stream.ReadExactlyAsync(reply, guard.Token);
            Assert.Equal(7, reply[0]);
        }
        await peer.WaitAsync(guard.Token);
    }

    [Theory]
    [InlineData(KingbaseSslMode.Require)]
    [InlineData(KingbaseSslMode.VerifyFull)]
    public async Task ConnectRejectsTlsModesForUnixSockets(KingbaseSslMode sslMode)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var directory = Path.Combine(Path.GetTempPath(), "kbux-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        try
        {
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                PgTransport.ConnectAsync(directory, UnixListener.Port, sslMode, guard.Token));
        }
        finally { Directory.Delete(directory); }
    }

    [Fact]
    public async Task CancelChannelSendsTheCancelPacketOnTheUnixSocket()
    {
        using var listener = new UnixListener();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var expected = PgFrontendMessages.CancelRequest(1234, 5678);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptAsync(guard.Token);
            var received = new byte[expected.Length];
            var read = 0;
            while (read < received.Length)
            {
                var count = await socket.ReceiveAsync(received.AsMemory(read), guard.Token);
                if (count == 0) break;
                read += count;
            }
            Assert.Equal(expected.Length, read);
            Assert.Equal(expected, received);
        }, guard.Token);
        await PgCancelChannel.SendAsync(listener.DirectoryPath, UnixListener.Port, 1234, 5678, guard.Token);
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task FullConnectionRunsACommandOverTheUnixSocket()
    {
        using var listener = new UnixListener();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var settings = new KingbaseConnectionStringBuilder
        {
            Host = listener.DirectoryPath, Port = UnixListener.Port, Database = "db", Username = "user",
            Password = "private-password", SslMode = KingbaseSslMode.Disable, Pooling = false
        };
        using var connection = new KingbaseConnection(settings.ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptAsync(guard.Token);
            using var stream = new NetworkStream(socket, ownsSocket: true);
            await Initialize(stream, guard.Token);
            var frames = await ReadExtended(stream, guard.Token);
            Assert.Contains("SELECT 42", Encoding.UTF8.GetString(frames[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Value("42"), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using (var command = new KingbaseCommand("SELECT 42", connection))
            Assert.Equal(42, await command.ExecuteScalarAsync(guard.Token));
        connection.Close();
        await peer.WaitAsync(guard.Token);
    }
}
