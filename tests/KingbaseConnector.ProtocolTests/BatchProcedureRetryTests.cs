using System.Data;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>Q11: a batch StoredProcedure item retries the function form once as CALL.</summary>
public sealed class BatchProcedureRetryTests
{
    static byte[] NamedDescription(string name, uint typeOid, short size) => Frame('T', Join([(byte)0, (byte)1],
        Join(Encoding.UTF8.GetBytes(name + "\0"), new byte[6], Int32(unchecked((int)typeOid)),
            [(byte)(size >> 8), (byte)size], Int32(-1), [(byte)0, (byte)0])));

    static byte[] ProcedureRejected() => Join(Frame('E', Encoding.ASCII.GetBytes("SERROR\0C42809\0Mprivate-error\0\0")), Ready());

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
    public Task BufferedBatchProcedureRetriesAsCallAndMapsInputOutput() => Run(async (stream, token) =>
    {
        var first = await ReadExtended(stream, token);
        Assert.Contains("SELECT * FROM \"pg_temp\".\"proc\"($1)", Encoding.UTF8.GetString(first[0]), StringComparison.Ordinal);
        await stream.WriteAsync(ProcedureRejected(), token);
        var second = await ReadExtended(stream, token);
        var parse = second[0];
        Assert.Contains("CALL \"pg_temp\".\"proc\"($1)", Encoding.UTF8.GetString(parse), StringComparison.Ordinal);
        var typeOid = (uint)((parse[^4] << 24) | (parse[^3] << 16) | (parse[^2] << 8) | parse[^1]);
        await stream.WriteAsync(Join(Frame('1'), Frame('2'), NamedDescription("x", typeOid, 4), Row(["42"]), Complete(), Ready()), token);
    }, async (connection, token) =>
    {
        using var batch = connection.CreateBatch();
        var routine = batch.CreateBatchCommand();
        routine.CommandText = "pg_temp.proc";
        routine.CommandType = CommandType.StoredProcedure;
        var value = new KingbaseParameter("x", 21) { Direction = ParameterDirection.InputOutput, DbType = DbType.Int32 };
        routine.Parameters.Add(value);
        batch.BatchCommands.Add(routine);
        await batch.ExecuteNonQueryAsync(token);
        Assert.Equal(42, value.Value);
        Assert.Equal(KingbaseBatchCommandStatus.Succeeded, routine.ExecutionStatus);
        Assert.Null(batch.FailedCommandIndex);
    });

    [Fact]
    public Task StreamingBatchProcedureRetriesAsCall() => Run(async (stream, token) =>
    {
        var first = await ReadExtended(stream, token);
        Assert.Contains("SELECT * FROM \"pg_temp\".\"touch\"($1)", Encoding.UTF8.GetString(first[0]), StringComparison.Ordinal);
        await stream.WriteAsync(ProcedureRejected(), token);
        var second = await ReadExtended(stream, token);
        Assert.Contains("CALL \"pg_temp\".\"touch\"($1)", Encoding.UTF8.GetString(second[0]), StringComparison.Ordinal);
        await stream.WriteAsync(Value("42"), token);
    }, async (connection, token) =>
    {
        using var batch = connection.CreateBatch();
        var routine = batch.CreateBatchCommand();
        routine.CommandText = "pg_temp.touch";
        routine.CommandType = CommandType.StoredProcedure;
        routine.Parameters.AddWithValue("x", 21);
        batch.BatchCommands.Add(routine);
        using (var reader = await batch.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(42, await reader.GetFieldValueAsync<int>(0, token));
            Assert.False(await reader.ReadAsync(token));
            Assert.False(await reader.NextResultAsync(token));
        }
        Assert.Equal(KingbaseBatchCommandStatus.Succeeded, routine.ExecutionStatus);
        Assert.Null(batch.FailedCommandIndex);
    });
}
