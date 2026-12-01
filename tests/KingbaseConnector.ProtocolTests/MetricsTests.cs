using System.Diagnostics.Metrics;
using System.Net.Sockets;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PoolExecutionTests;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E96: duration and row instruments, recorded only when a listener enables them.</summary>
[Collection("ActivityDiagnostics")]
public sealed class MetricsTests
{
    sealed record Sample(string Instrument, string Unit, double Value, IReadOnlyDictionary<string, object?> Tags);

    sealed class Capture : IDisposable
    {
        readonly MeterListener _listener = new();
        public List<Sample> Samples { get; } = new();
        public Capture()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == KingbaseMetrics.MeterName) listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            {
                lock (Samples) Samples.Add(new Sample(instrument.Name, instrument.Unit ?? "", value, Copy(tags)));
            });
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                lock (Samples) Samples.Add(new Sample(instrument.Name, instrument.Unit ?? "", value, Copy(tags)));
            });
            _listener.Start();
        }
        static Dictionary<string, object?> Copy(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags) copy[tag.Key] = tag.Value;
            return copy;
        }
        public void Dispose() => _listener.Dispose();
        public List<Sample> Snapshot() { lock (Samples) return Samples.ToList(); }
    }

    [Fact]
    public async Task ScalarCommandRecordsOneDurationWithoutAnErrorTag()
    {
        using var capture = new Capture();
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var settings = Settings(listener);
        using var connection = new KingbaseConnection(settings.ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await ReadExtended(stream, guard.Token); await stream.WriteAsync(Value("7"), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("SELECT 7", connection);
        Assert.Equal(7, await command.ExecuteScalarAsync(guard.Token));
        connection.Close(); await peer.WaitAsync(guard.Token);
        var sample = Assert.Single(capture.Snapshot(), item => item.Instrument == "db.client.operation.duration");
        Assert.Equal("s", sample.Unit);
        Assert.InRange(sample.Value, 0D, 60D);
        Assert.Equal("kingbase", sample.Tags["db.system.name"]);
        Assert.Equal("scalar", sample.Tags["db.operation.name"]);
        Assert.False(sample.Tags.ContainsKey("error.type"));
    }

    [Fact]
    public async Task RejectedCommandRecordsTheStateAsTheErrorTag()
    {
        using var capture = new Capture();
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var settings = Settings(listener);
        using var connection = new KingbaseConnection(settings.ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await ReadExtended(stream, guard.Token);
            await stream.WriteAsync(Join(Frame('E', Encoding.ASCII.GetBytes("SERROR\0C22012\0Mprivate-error\0\0")), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("SELECT 1/0", connection);
        await Assert.ThrowsAsync<KingbaseException>(() => command.ExecuteScalarAsync(guard.Token));
        connection.Close(); await peer.WaitAsync(guard.Token);
        var sample = Assert.Single(capture.Snapshot(), item => item.Instrument == "db.client.operation.duration");
        Assert.Equal("scalar", sample.Tags["db.operation.name"]);
        Assert.Equal("22012", sample.Tags["error.type"]);
        Assert.DoesNotContain(capture.Snapshot(), item => item.Instrument == "kingbase.copy.rows");
    }

    [Fact]
    public async Task CopyRecordsDurationAndRowsWithFormatAndDirection()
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
        var samples = capture.Snapshot();
        var duration = Assert.Single(samples, item => item.Instrument == "db.client.operation.duration");
        Assert.Equal("copy", duration.Tags["db.operation.name"]);
        Assert.Equal("binary", duration.Tags["kingbase.copy.format"]);
        Assert.Equal("export", duration.Tags["kingbase.copy.direction"]);
        Assert.Null(duration.Tags["error.type"]);
        var rows = Assert.Single(samples, item => item.Instrument == "kingbase.copy.rows");
        Assert.Equal(2D, rows.Value);
        Assert.Equal("{row}", rows.Unit);
    }
}
