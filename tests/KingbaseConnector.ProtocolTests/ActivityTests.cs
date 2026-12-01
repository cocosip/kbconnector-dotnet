using System.Diagnostics;
using System.Net.Sockets;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PoolExecutionTests;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E95: command and COPY spans, created only when a listener samples them and never carrying SQL text.</summary>
[Collection("ActivityDiagnostics")]
public sealed class ActivityTests
{
    sealed class Capture : IDisposable
    {
        readonly ActivityListener _listener;
        public List<Activity> Spans { get; } = new();
        public Capture()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == KingbaseActivities.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => { lock (Spans) Spans.Add(activity); }
            };
            ActivitySource.AddActivityListener(_listener);
        }
        public void Dispose() => _listener.Dispose();
        public List<Activity> Snapshot() { lock (Spans) return Spans.ToList(); }
    }

    [Fact]
    public async Task CommandSpanCarriesOperationTagsAndNoSql()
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
        var span = Assert.Single(capture.Snapshot(), item => item.DisplayName == "kingbase.command");
        Assert.Equal(ActivityKind.Client, span.Kind);
        Assert.Equal(KingbaseActivities.SourceName, span.Source.Name);
        Assert.Equal("kingbase", span.GetTagItem("db.system.name"));
        Assert.Equal("scalar", span.GetTagItem("db.operation.name"));
        Assert.Equal(ActivityStatusCode.Ok, span.Status);
        Assert.Null(span.GetTagItem("db.response.status_code"));
        Assert.DoesNotContain("SELECT", span.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocallyRejectedCommandEndsInAnErrorSpanWithoutAState()
    {
        using var capture = new Capture();
        using var listener = Listen();
        await using var connection = new KingbaseConnection(Configuration(listener).ConnectionString);
        using var command = new KingbaseCommand("SELECT 1", connection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => command.ExecuteScalarAsync());
        var span = Assert.Single(capture.Snapshot(), item => item.DisplayName == "kingbase.command");
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal("scalar", span.GetTagItem("db.operation.name"));
        Assert.Null(span.GetTagItem("db.response.status_code"));
    }

    [Fact]
    public async Task CopySpanReportsFormatAndDirection()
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
        var span = Assert.Single(capture.Snapshot(), item => item.DisplayName == "kingbase.copy");
        Assert.Equal("copy", span.GetTagItem("db.operation.name"));
        Assert.Equal("binary", span.GetTagItem("kingbase.copy.format"));
        Assert.Equal("export", span.GetTagItem("kingbase.copy.direction"));
        Assert.Equal(ActivityStatusCode.Ok, span.Status);
        Assert.DoesNotContain("COPY", span.ToString(), StringComparison.Ordinal);
    }
}

[CollectionDefinition("ActivityDiagnostics", DisableParallelization = true)]
public sealed class ActivityDiagnosticsCollection;
