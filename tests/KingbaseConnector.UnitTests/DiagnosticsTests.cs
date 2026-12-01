using System.Diagnostics.Tracing;

namespace KingbaseConnector.UnitTests;

public sealed class DiagnosticsTests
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
    public void EventSourcePublishesIdentifiersCountsAndModeNamesOnly()
    {
        using var capture = new Capture();
        KingbaseConnectorEventSource.Log.ConnectionOpened(7, "PostgreSql", pooled: true);
        KingbaseConnectorEventSource.Log.PoolRented(3, 2, 1);
        KingbaseConnectorEventSource.Log.PoolReturned(3, 2, 2);
        KingbaseConnectorEventSource.Log.ConnectionClosed(7);
        KingbaseConnectorEventSource.Log.ConnectionBroken(8);
        KingbaseConnectorEventSource.Log.PoolCreated(3, 8);
        KingbaseConnectorEventSource.Log.CommandStarted(9, "scalar");
        KingbaseConnectorEventSource.Log.CommandFinished(9, "scalar", 12, 1, "23505");
        KingbaseConnectorEventSource.Log.PoolDisposed(3);

        lock (capture.Events)
        {
            Assert.Equal(new[] { "ConnectionOpened", "PoolRented", "PoolReturned", "ConnectionClosed", "ConnectionBroken", "PoolCreated", "CommandStarted", "CommandFinished", "PoolDisposed" },
                capture.Events.Select(e => e.EventName).ToArray());
            Assert.Equal(new object?[] { 7, "PostgreSql", true }, capture.Events[0].Payload!.ToArray());
            Assert.Equal(new object?[] { 3, 2, 1 }, capture.Events[1].Payload!.ToArray());
            Assert.Equal(new object?[] { 3, 2, 2 }, capture.Events[2].Payload!.ToArray());
            Assert.Equal(new object?[] { 7 }, capture.Events[3].Payload!.ToArray());
            Assert.Equal(new object?[] { 8 }, capture.Events[4].Payload!.ToArray());
            Assert.Equal(new object?[] { 3, 8 }, capture.Events[5].Payload!.ToArray());
            Assert.Equal(new object?[] { 9, "scalar" }, capture.Events[6].Payload!.ToArray());
            Assert.Equal(new object?[] { 9, "scalar", 12L, 1, "23505" }, capture.Events[7].Payload!.ToArray());
            Assert.Equal(new object?[] { 3 }, capture.Events[8].Payload!.ToArray());
        }
    }

    [Fact]
    public void EventSourceIsASingleNamedSource()
    {
        Assert.Same(KingbaseConnectorEventSource.Log, KingbaseConnectorEventSource.Log);
        Assert.Equal("KingbaseConnector", KingbaseConnectorEventSource.Log.Name);
    }
}
