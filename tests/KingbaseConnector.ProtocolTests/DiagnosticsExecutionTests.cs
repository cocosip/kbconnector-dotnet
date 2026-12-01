using System.Diagnostics.Tracing;
using System.Net.Sockets;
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
            var finished = capture.Events.Single(item => item.EventName == "CommandFinished");
            Assert.Equal("scalar", finished.Payload![1]);
            Assert.Equal("", finished.Payload![4]);
            Assert.All(capture.Events, item => Assert.DoesNotContain(item.Payload!,
                value => value is string text && text.Contains("SELECT", StringComparison.Ordinal)));
        }
    }
}
