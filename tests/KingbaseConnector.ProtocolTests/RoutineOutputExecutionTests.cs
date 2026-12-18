using System.Data;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>Q11: routine outputs across streaming and batch execution paths.</summary>
public sealed class RoutineOutputExecutionTests
{
    static byte[] NamedDescription(string name, uint typeOid, short size) => Frame('T', Join([(byte)0, (byte)1],
        Join(Encoding.UTF8.GetBytes(name + "\0"), new byte[6], Int32(unchecked((int)typeOid)),
            [(byte)(size >> 8), (byte)size], Int32(-1), [(byte)0, (byte)0])));

    static uint ParseTypeOid(byte[] parse) => (uint)((parse[^4] << 24) | (parse[^3] << 16) | (parse[^2] << 8) | parse[^1]);

    [Fact]
    public Task RoutineOutputMappingPreservesOriginalValuesWhenALaterColumnIsMissing() => Run(async (stream, token) =>
    {
        await ReadExtended(stream, token);
        await stream.WriteAsync(Join(Frame('1'), Frame('2'), NamedDescription("first", uint.MaxValue, 4),
            Row(["42"]), Complete(), Ready()), token);
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("pg_temp.missing_output", connection) { CommandType = CommandType.StoredProcedure };
        var first = new KingbaseParameter("first", 7) { Direction = ParameterDirection.Output };
        var second = new KingbaseParameter("second", 8) { Direction = ParameterDirection.Output };
        command.Parameters.Add(first); command.Parameters.Add(second);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => command.ExecuteNonQueryAsync(token));
        Assert.Contains("second", error.Message, StringComparison.Ordinal);
        Assert.Equal(7, first.Value);
        Assert.Equal(8, second.Value);
        Assert.Equal(ConnectionState.Open, connection.State);
    });

    [Fact]
    public Task RoutineOutputMappingPreservesOriginalValuesWhenALaterValueFailsToDecode() => Run(async (stream, token) =>
    {
        await ReadExtended(stream, token);
        await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(2, uint.MaxValue, 4),
            Row(["42", "bad"]), Complete(), Ready()), token);
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("pg_temp.bad_output", connection) { CommandType = CommandType.StoredProcedure };
        var first = new KingbaseParameter("c0", 7) { Direction = ParameterDirection.Output };
        var second = new KingbaseParameter("c1", 8) { Direction = ParameterDirection.Output };
        command.Parameters.Add(first); command.Parameters.Add(second);
        await Assert.ThrowsAsync<FormatException>(() => command.ExecuteNonQueryAsync(token));
        Assert.Equal(7, first.Value);
        Assert.Equal(8, second.Value);
        Assert.Equal(ConnectionState.Open, connection.State);
    });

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
    public Task StreamingStoredProcedureWithOutputMapsFirstRow() => Run(async (stream, token) =>
    {
        var frames = await ReadExtended(stream, token);
        Assert.Contains("SELECT * FROM \"pg_temp\".\"sum\"($1)", Encoding.UTF8.GetString(frames[0]), StringComparison.Ordinal);
        await stream.WriteAsync(Join(Frame('1'), Frame('2'), NamedDescription("total", ParseTypeOid(frames[0]), 4),
            Row(["12"]), Row(["13"]), Complete(), Ready()), token);
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("pg_temp.sum", connection) { CommandType = CommandType.StoredProcedure };
        var total = new KingbaseParameter { ParameterName = "total", Direction = ParameterDirection.Output, DbType = DbType.Int32 };
        command.Parameters.Add(new KingbaseParameter("value", 5) );
        command.Parameters.Add(total);
        using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token))
        {
            Assert.Equal(12, total.Value);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(12, reader.GetInt32(0));
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(13, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(token));
        }
        Assert.Equal(12, total.Value);
    });

    [Fact]
    public Task StreamingStoredProcedureWithOutputWaitsOnlyForItsFirstRow()
    {
        var releaseNextRow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Run(async (stream, token) =>
        {
            var frames = await ReadExtended(stream, token);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), NamedDescription("total", ParseTypeOid(frames[0]), 4),
                Row(["12"])), token);
            await releaseNextRow.Task.WaitAsync(token);
            await stream.WriteAsync(Join(Row(["13"]), Complete(), Ready()), token);
        }, async (connection, token) =>
        {
            using var command = new KingbaseCommand("pg_temp.sum", connection) { CommandType = CommandType.StoredProcedure };
            var total = new KingbaseParameter { ParameterName = "total", Direction = ParameterDirection.Output, DbType = DbType.Int32 };
            command.Parameters.Add(new KingbaseParameter("value", 5));
            command.Parameters.Add(total);
            using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
            Assert.Equal(12, total.Value);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(12, reader.GetInt32(0));
            releaseNextRow.TrySetResult(true);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(13, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(token));
        });
    }

    [Fact]
    public Task StreamingStoredProcedureWithoutOutputsRunsOnTheStreamingPath() => Run(async (stream, token) =>
    {
        var frames = await ReadExtended(stream, token);
        Assert.Contains("SELECT * FROM \"pg_temp\".\"plus_one\"($1)", Encoding.UTF8.GetString(frames[0]), StringComparison.Ordinal);
        await stream.WriteAsync(Value("42"), token);
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("pg_temp.plus_one", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddWithValue("value", 41);
        using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(42, reader.GetInt32(0));
        Assert.False(await reader.ReadAsync(token));
    });

    [Fact]
    public Task BatchRunsStoredProcedureAndTableDirectInOrder() => Run(async (stream, token) =>
    {
        var frames = await ReadExtended(stream, token);
        Assert.Contains("SELECT * FROM \"pg_temp\".\"sum\"($1)", Encoding.UTF8.GetString(frames[0]), StringComparison.Ordinal);
        await stream.WriteAsync(Join(Frame('1'), Frame('2'), NamedDescription("total", ParseTypeOid(frames[0]), 4),
            Row(["12"]), Complete(), Ready()), token);
        var table = await ReadExtended(stream, token);
        Assert.Contains("SELECT * FROM \"pg_temp\".\"Items\"", Encoding.UTF8.GetString(table[0]), StringComparison.Ordinal);
        await stream.WriteAsync(Value("42"), token);
    }, async (connection, token) =>
    {
        using var batch = connection.CreateBatch();
        var routine = batch.CreateBatchCommand();
        routine.CommandText = "pg_temp.sum";
        routine.CommandType = CommandType.StoredProcedure;
        routine.Parameters.AddWithValue("value", 5);
        var total = new KingbaseParameter { ParameterName = "total", Direction = ParameterDirection.Output, DbType = DbType.Int32 };
        routine.Parameters.Add(total);
        batch.BatchCommands.Add(routine);
        var table = batch.CreateBatchCommand();
        table.CommandText = "pg_temp.Items";
        table.CommandType = CommandType.TableDirect;
        batch.BatchCommands.Add(table);
        using (var reader = await batch.ExecuteReaderAsync(token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(12, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(token));
            Assert.True(await reader.NextResultAsync(token));
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(42, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(token));
            Assert.False(await reader.NextResultAsync(token));
        }
        Assert.Equal(12, total.Value);
        Assert.Equal(KingbaseBatchCommandStatus.Succeeded, routine.ExecutionStatus);
        Assert.Equal(KingbaseBatchCommandStatus.Succeeded, table.ExecutionStatus);
        Assert.Null(batch.FailedCommandIndex);
    });

    [Fact]
    public Task StreamingBatchWithRoutineOutputMapsFirstRow() => Run(async (stream, token) =>
    {
        var frames = await ReadExtended(stream, token);
        await stream.WriteAsync(Join(Frame('1'), Frame('2'), NamedDescription("total", ParseTypeOid(frames[0]), 4),
            Row(["12"]), Complete(), Ready()), token);
        await ReadExtended(stream, token);
        await stream.WriteAsync(Value("42"), token);
    }, async (connection, token) =>
    {
        using var batch = connection.CreateBatch();
        var routine = batch.CreateBatchCommand();
        routine.CommandText = "pg_temp.sum";
        routine.CommandType = CommandType.StoredProcedure;
        var total = new KingbaseParameter("total", 5) { Direction = ParameterDirection.InputOutput, DbType = DbType.Int32 };
        routine.Parameters.Add(total);
        batch.BatchCommands.Add(routine);
        var table = batch.CreateBatchCommand();
        table.CommandText = "pg_temp.Items";
        table.CommandType = CommandType.TableDirect;
        batch.BatchCommands.Add(table);
        using (var reader = await batch.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token))
        {
            Assert.Equal(12, total.Value);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(12, reader.GetInt32(0));
            Assert.True(await reader.NextResultAsync(token));
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(42, reader.GetInt32(0));
        }
        Assert.Equal(12, total.Value);
    });
}
