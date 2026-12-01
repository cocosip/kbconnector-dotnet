using System.Diagnostics.Tracing;
using System.Net.Sockets;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PoolExecutionTests;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

[Collection(nameof(GlobalPoolRegistryCollection))]
public sealed class DiagnosticsExecutionTests
{
    sealed class Capture : EventListener
    {
        public List<EventWrittenEventArgs> Events { get; } = new();
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == KingbaseConnectorEventSource.SourceName) EnableEvents(eventSource, EventLevel.Verbose);
        }
        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventSource.Name != KingbaseConnectorEventSource.SourceName) return;
            lock (Events) Events.Add(eventData);
        }
    }

    [Fact]
    public async Task PooledLifecycleReportsPoolAndConnectionEventsWithoutSql()
    {
        using var capture = new Capture();
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var source = new KingbaseDataSourceBuilder(Configuration(listener).ConnectionString).Build();
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await InitializePool(stream, guard.Token);
            await Query(stream, "SELECT 7", uint.MaxValue, guard.Token);
            await Reset(stream, guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using (var connection = source.CreateConnection())
        {
            await connection.OpenAsync(guard.Token);
            using var command = new KingbaseCommand("SELECT 7", connection);
            Assert.Equal(7, await command.ExecuteScalarAsync(guard.Token));
            connection.Close();
        }
        source.Dispose();
        await peer.WaitAsync(guard.Token);
        lock (capture.Events)
        {
            var names = capture.Events.Select(item => item.EventName).ToList();
            Assert.Contains("ConnectionOpened", names);
            Assert.Contains("PoolRented", names);
            Assert.Contains("PoolReturned", names);
            Assert.Contains("ConnectionClosed", names);
            Assert.Contains("PoolCreated", names);
            Assert.Contains("PoolDisposed", names);
            Assert.Contains("CommandStarted", names);
            Assert.Contains("CommandFinished", names);
            Assert.Contains(capture.Events, item => item.EventName == "CommandFinished" &&
                (string)item.Payload![1]! == "scalar" && (string)item.Payload![4]! == "");
            Assert.All(capture.Events, item => Assert.DoesNotContain(item.Payload!,
                value => value is string text && text.Contains("SELECT", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task TransactionLifecycleReportsStartAndEndWithoutSql()
    {
        using var capture = new Capture();
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token); using var stream = socket.GetStream();
            await Initialize(stream, guard.Token);
            await SavepointExecutionTests.Limit(stream, guard.Token);
            await Expect(stream, "BEGIN ISOLATION LEVEL READ COMMITTED", "BEGIN", 'T', guard.Token);
            await Expect(stream, "SELECT 7", "SELECT 1", 'T', guard.Token);
            await Expect(stream, "COMMIT", "COMMIT", 'I', guard.Token);
            await Expect(stream, "BEGIN ISOLATION LEVEL READ COMMITTED", "BEGIN", 'T', guard.Token);
            await Expect(stream, "ROLLBACK", "ROLLBACK", 'I', guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        var committed = await connection.BeginTransactionAsync(guard.Token);
        using (var command = new KingbaseCommand("SELECT 7", connection) { Transaction = committed }) await command.ExecuteNonQueryAsync(guard.Token);
        await committed.CommitAsync(guard.Token); committed.Dispose();
        KingbaseTransaction disposed;
        using (disposed = await connection.BeginTransactionAsync(guard.Token)) { }
        connection.Close(); await peer.WaitAsync(guard.Token);
        lock (capture.Events)
        {
            var starts = capture.Events.Where(item => item.EventName == "TransactionStarted").ToDictionary(item => (int)item.Payload![0]!);
            var ends = capture.Events.Where(item => item.EventName == "TransactionEnded").ToDictionary(item => (int)item.Payload![0]!);
            Assert.True(starts.TryGetValue(committed.Id, out var committedStart));
            Assert.Equal("READ COMMITTED", committedStart!.Payload![1]!); Assert.Equal(false, committedStart.Payload![2]!);
            Assert.Equal("commit", ends[committed.Id].Payload![1]!);
            Assert.True(starts.ContainsKey(disposed.Id));
            Assert.Equal("dispose", ends[disposed.Id].Payload![1]!);
            Assert.All(capture.Events, item => Assert.DoesNotContain(item.Payload!,
                value => value is string text && text.Contains("SELECT", StringComparison.Ordinal)));
        }
    }

    static async Task Expect(Stream stream, string sql, string tag, char status, CancellationToken token)
    {
        var frames = await ReadExtended(stream, token);
        Assert.Equal(Frame('P', Join([0], Encoding.UTF8.GetBytes(sql + "\0"), [0, 0])), frames[0]);
        await stream.WriteAsync(Join(Frame('1'), Frame('2'), Frame('n'), Frame('C', Encoding.UTF8.GetBytes(tag + "\0")), Frame('Z', [(byte)status])), token);
    }

    [Fact]
    public async Task CopyLifecycleReportsFormatDirectionAndRowsWithoutSql()
    {
        using var capture = new Capture();
        await CopyExecutionTests.Run(async (connection, token) =>
        {
            using var copy = await connection.BeginRawBinaryCopyAsync("COPY items TO STDOUT (FORMAT BINARY)", token);
            using var received = new MemoryStream(); await copy.CopyToAsync(received, 4096, token);
        }, async (stream, token) =>
        {
            await ReadQueryAsync(stream, token);
            await stream.WriteAsync(Join(CopyExecutionTests.Response(false, true), Frame('d'), Frame('d', new byte[] { 1 }), Frame('c'), CopyExecutionTests.Tail(2)), token);
        });
        lock (capture.Events)
        {
            Assert.Contains(capture.Events, item => item.EventName == "CopyStarted" &&
                (string)item.Payload![1]! == "binary" && (string)item.Payload![2]! == "export");
            Assert.Contains(capture.Events, item => item.EventName == "CopyFinished" &&
                (string)item.Payload![1]! == "binary" && (string)item.Payload![2]! == "export" &&
                (long)item.Payload![4]! == 2L && (string)item.Payload![5]! == "");
        }
    }

    [Fact]
    public async Task CanceledCopyReportsImportWithoutRows()
    {
        using var capture = new Capture();
        await CopyExecutionTests.Run(async (connection, token) =>
        {
            var copy = await connection.BeginRawBinaryCopyAsync("COPY items FROM STDIN (FORMAT BINARY)", token);
            await copy.WriteAsync(new byte[9], 0, 9, token);
            await copy.CancelAsync(token);
        }, async (stream, token) =>
        {
            await ReadQueryAsync(stream, token);
            await stream.WriteAsync(CopyExecutionTests.Response(true, true), token);
            Assert.Equal('d', (await CopyExecutionTests.Frontend(stream, token)).Code);
            Assert.Equal('f', (await CopyExecutionTests.Frontend(stream, token)).Code);
            await stream.WriteAsync(CopyExecutionTests.Error("57014"), token);
        });
        lock (capture.Events)
        {
            Assert.Contains(capture.Events, item => item.EventName == "CopyStarted" &&
                (string)item.Payload![1]! == "binary" && (string)item.Payload![2]! == "import");
            Assert.Contains(capture.Events, item => item.EventName == "CopyFinished" &&
                (string)item.Payload![2]! == "import" && (long)item.Payload![4]! == -1L);
        }
    }
}