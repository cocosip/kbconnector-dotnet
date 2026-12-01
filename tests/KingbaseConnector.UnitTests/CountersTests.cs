using System.Diagnostics.Tracing;

namespace KingbaseConnector.UnitTests;

public sealed class CountersTests
{
    [Fact]
    public async Task SampledCountersPublishCommandAndCopyDurations()
    {
        // Constructing the source before the listener attaches keeps the counter group off the constructor path.
        KingbaseConnectorEventSource.Log.RecordCommandDuration(0);
        using var capture = new CounterCapture();
        KingbaseConnectorEventSource.Log.RecordCommandDuration(12.5);
        KingbaseConnectorEventSource.Log.RecordCopyDuration(30);
        var counters = await capture.CollectAsync(TimeSpan.FromSeconds(8), 2);
        Assert.True(counters.Count > 0, "no counter payloads were published");
        Assert.Contains(counters, item => item.Name == "command.duration" && item.Count >= 1 && item.Mean > 0);
        Assert.Contains(counters, item => item.Name == "copy.duration" && item.Count >= 1 && item.Mean > 0);
    }

    sealed class CounterCapture : EventListener
    {
        readonly List<(string Name, long Count, double Mean)> _counters = new();

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            base.OnEventSourceCreated(eventSource);
            if (eventSource.Name != KingbaseConnectorEventSource.SourceName) return;
            EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All,
                new Dictionary<string, string?> { ["EventCounterIntervalSec"] = "1" });
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventSource?.Name != KingbaseConnectorEventSource.SourceName) return;
            if (eventData.Payload is not { Count: > 0 } payload || payload[0] is not IDictionary<string, object?> counter) return;
            if (!counter.TryGetValue("Name", out var nameValue) || nameValue is not string name) return;
            var count = counter.TryGetValue("Count", out var countValue) ? Convert.ToInt64(countValue, System.Globalization.CultureInfo.InvariantCulture) : 0;
            var mean = counter.TryGetValue("Mean", out var meanValue) ? Convert.ToDouble(meanValue, System.Globalization.CultureInfo.InvariantCulture) : 0;
            lock (_counters) _counters.Add((name, count, mean));
        }

        internal async Task<List<(string Name, long Count, double Mean)>> CollectAsync(TimeSpan timeout, int expected)
        {
            var stop = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < stop)
            {
                lock (_counters) if (_counters.Select(item => item.Name).Distinct().Count() >= expected) return _counters.ToList();
                await Task.Delay(100);
            }
            lock (_counters) return _counters.ToList();
        }
    }
}
