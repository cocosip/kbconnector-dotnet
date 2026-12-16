using System.Data;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>Q14: SQL Server-mode CALL reports NoData before its execution-time row shape and a trailing CALL tag.</summary>
public sealed class SqlServerCallProtocolTests
{
    static byte[] CallResponse() => Join(Frame('1'), Frame('2'), Frame('n'),
        Description(1, uint.MaxValue, 4), Row(["21"]), Complete(),
        Frame('C', Encoding.UTF8.GetBytes("CALL\0")), Ready());

    static async Task Run(Func<Stream, CancellationToken, Task> server, Func<KingbaseConnection, CancellationToken, Task> client)
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await Initialize(stream, guard.Token);
            await server(stream, guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        try { await client(connection, guard.Token); }
        finally { connection.Close(); }
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public Task BufferedCallAcceptsExecutionTimeDescriptionAndTrailingCompletion() => Run(async (stream, token) =>
    {
        var frames = await ReadExtended(stream, token);
        Assert.Contains("CALL kb_tsql.proc(21)", Encoding.UTF8.GetString(frames[0]), StringComparison.Ordinal);
        await stream.WriteAsync(CallResponse(), token);
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("CALL kb_tsql.proc(21)", connection);
        using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(21, reader.GetInt32(0));
        Assert.False(await reader.ReadAsync(token));
        Assert.False(await reader.NextResultAsync(token));
    });

    [Fact]
    public Task StreamingCallAcceptsExecutionTimeDescriptionAndTrailingCompletion() => Run(async (stream, token) =>
    {
        var frames = await ReadExtended(stream, token);
        Assert.Contains("CALL kb_tsql.proc(21)", Encoding.UTF8.GetString(frames[0]), StringComparison.Ordinal);
        await stream.WriteAsync(CallResponse(), token);
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("CALL kb_tsql.proc(21)", connection);
        using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(21, await reader.GetFieldValueAsync<int>(0, token));
        Assert.False(await reader.ReadAsync(token));
        Assert.False(await reader.NextResultAsync(token));
    });

    [Fact]
    public Task BufferedCallReturnsEveryProcedureRowsetInOrder() => Run(async (stream, token) =>
    {
        await ReadExtended(stream, token);
        await stream.WriteAsync(Join(Frame('1'), Frame('2'), Frame('n'),
            Description(1, uint.MaxValue, 4), Row(["21"]), Complete(),
            Description(1, uint.MaxValue, 4), Row(["22"]), Complete(),
            Frame('C', Encoding.UTF8.GetBytes("CALL\0")), Ready()), token);
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("CALL kb_tsql.two_sets(21)", connection);
        using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(21, reader.GetInt32(0));
        Assert.False(await reader.ReadAsync(token));
        Assert.True(await reader.NextResultAsync(token));
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(22, reader.GetInt32(0));
        Assert.False(await reader.ReadAsync(token));
        Assert.False(await reader.NextResultAsync(token));
    });
}
