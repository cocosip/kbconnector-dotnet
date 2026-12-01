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
        KingbaseConnectorEventSource.Log.TransactionStarted(11, "READ COMMITTED", readOnly: true);
        KingbaseConnectorEventSource.Log.TransactionEnded(11, "commit");
        KingbaseConnectorEventSource.Log.CopyStarted(12, "binary", "export");
        KingbaseConnectorEventSource.Log.CopyFinished(12, "binary", "export", 30L, 2L, "");

        var expected = new (string Name, object?[] Payload)[]
        {
            ("ConnectionOpened", [7, "PostgreSql", true]),
            ("PoolRented", [3, 2, 1]),
            ("PoolReturned", [3, 2, 2]),
            ("ConnectionClosed", [7]),
            ("ConnectionBroken", [8]),
            ("PoolCreated", [3, 8]),
            ("CommandStarted", [9, "scalar"]),
            ("CommandFinished", [9, "scalar", 12L, 1, "23505"]),
            ("PoolDisposed", [3]),
            ("TransactionStarted", [11, "READ COMMITTED", true]),
            ("TransactionEnded", [11, "commit"]),
            ("CopyStarted", [12, "binary", "export"]),
            ("CopyFinished", [12, "binary", "export", 30L, 2L, ""]),
        };
        // Other test collections emit into the same process-wide source, so the assertion is an ordered subsequence.
        lock (capture.Events)
        {
            var index = 0;
            foreach (var item in capture.Events)
                if (index < expected.Length && item.EventName == expected[index].Name && item.Payload!.SequenceEqual(expected[index].Payload)) index++;
            Assert.Equal(expected.Length, index);
        }
    }

    [Fact]
    public void EventSourceIsASingleNamedSource()
    {
        Assert.Same(KingbaseConnectorEventSource.Log, KingbaseConnectorEventSource.Log);
        Assert.Equal("KingbaseConnector", KingbaseConnectorEventSource.Log.Name);
    }
}
