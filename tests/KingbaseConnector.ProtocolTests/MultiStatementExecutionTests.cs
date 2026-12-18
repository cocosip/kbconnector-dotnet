using System.Data;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;
using static KingbaseConnector.ProtocolTests.PublicPreparedTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>Q06: parameterless multi-statement SQL blocks execute through the simple query protocol.</summary>
public sealed class MultiStatementExecutionTests
{
    static byte[] Tag(string tag) => Frame('C', Encoding.ASCII.GetBytes(tag + "\0"));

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
    public Task ParameterlessMultipleStatementsUseSimpleQueryAndExposeEveryResult() => Run(async (stream, token) =>
    {
        Assert.Equal("SELECT 1; SELECT 'two'", await ReadQueryAsync(stream, token));
        await stream.WriteAsync(Join(
            Description(1, uint.MaxValue, 4), Row(["1"]), Tag("SELECT 1"),
            Description(1, 9004, -1), Row(["two"]), Tag("SELECT 1"), Ready()), token);
        var frames = await ReadExtended(stream, token);
        Assert.Contains("SELECT 42\0", Encoding.UTF8.GetString(frames[0]));
        await stream.WriteAsync(Value("42"), token);
    }, async (connection, token) =>
    {
        using (var command = new KingbaseCommand("SELECT 1; SELECT 'two'", connection))
        using (var reader = await command.ExecuteReaderAsync(token))
        {
            Assert.Equal(-1, reader.RecordsAffected);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(1, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(token));
            Assert.True(await reader.NextResultAsync(token));
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("two", reader.GetString(0));
            Assert.False(await reader.ReadAsync(token));
            Assert.False(await reader.NextResultAsync(token));
        }
        using var followUp = new KingbaseCommand("SELECT 42", connection);
        Assert.Equal(42, await followUp.ExecuteScalarAsync(token));
    });

    [Fact]
    public Task ParameterlessMultipleStatementsExposeAffectedCountsAndScalar() => Run(async (stream, token) =>
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.Equal("UPDATE items SET a = 1; INSERT INTO items VALUES (2); SELECT 3", await ReadQueryAsync(stream, token));
            await stream.WriteAsync(Join(
                Tag("UPDATE 2"), Tag("INSERT 0 1"),
                Description(1, uint.MaxValue, 4), Row(["3"]), Tag("SELECT 1"), Ready()), token);
        }
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("UPDATE items SET a = 1; INSERT INTO items VALUES (2); SELECT 3", connection);
        Assert.Equal(3, await command.ExecuteNonQueryAsync(token));
        Assert.Equal(3, await command.ExecuteScalarAsync(token));
    });

    [Fact]
    public Task ParameterizedMultipleStatementsExecuteSeparatelyWithNamedParameters() => Run(async (stream, token) =>
    {
        var first = await ReadExtended(stream, token);
        Assert.Contains("SELECT $1\0", Encoding.UTF8.GetString(first[0]));
        await stream.WriteAsync(Join(
            Frame('1'), Frame('2'), Description(1, uint.MaxValue, 4), Row(["7"]), Tag("SELECT 1"), Ready()), token);
        var second = await ReadExtended(stream, token);
        Assert.Contains("SELECT $1 + $2\0", Encoding.UTF8.GetString(second[0]));
        await stream.WriteAsync(Join(
            Frame('1'), Frame('2'), Description(1, uint.MaxValue, 4), Row(["12"]), Tag("SELECT 1"), Ready()), token);
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("SELECT :a; SELECT :b + :a", connection);
        command.Parameters.AddWithValue("a", 7);
        command.Parameters.AddWithValue("b", 5);
        using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(7, reader.GetInt32(0));
        Assert.True(await reader.NextResultAsync(token));
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(12, reader.GetInt32(0));
        Assert.False(await reader.NextResultAsync(token));
    });

    [Fact]
    public Task PreparingMultipleStatementsPreparesEachStatement() => Run(async (stream, token) =>
    {
        var first = await ReadFrames(stream, "PS", token);
        Assert.Contains("SELECT 1", Encoding.UTF8.GetString(first[0]));
        await stream.WriteAsync(Join(Frame('1'), Ready()), token);
        var second = await ReadFrames(stream, "PS", token);
        Assert.Contains("SELECT 2", Encoding.UTF8.GetString(second[0]));
        await stream.WriteAsync(Join(Frame('1'), Ready()), token);
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("SELECT 1; SELECT 2", connection);
        await command.PrepareAsync(token);
        Assert.Equal(ConnectionState.Open, connection.State);
    });

    [Fact]
    public Task SequentialAccessStreamsEachStatementInMultiStatementBlock() => Run(async (stream, token) =>
    {
        await ReadExtended(stream, token);
        await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, uint.MaxValue, 4), Row(["1"]), Tag("SELECT 1"), Ready()), token);
        await ReadExtended(stream, token);
        await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, uint.MaxValue, 4), Row(["2"]), Tag("SELECT 1"), Ready()), token);
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("SELECT 1; SELECT 2", connection);
        using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(1, reader.GetInt32(0));
        Assert.True(await reader.NextResultAsync(token));
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(2, reader.GetInt32(0));
    });

    [Fact]
    public Task MultiStatementSchemaOnlyDescribesEachStatementWithoutExecuting() => Run(async (stream, token) =>
    {
        await ReadFrames(stream, "PDS", token);
        await stream.WriteAsync(Join(Frame('1'), SchemaOnlyTests.Parameters(), Description(1, uint.MaxValue, 4), Ready()), token);
        await ReadFrames(stream, "PDS", token);
        await stream.WriteAsync(Join(Frame('1'), SchemaOnlyTests.Parameters(), Description(1, 9004, -1), Ready()), token);
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("SELECT 1; SELECT 'two'", connection);
        using var reader = await command.ExecuteReaderAsync(CommandBehavior.SchemaOnly, token);
        Assert.Equal(1, reader.FieldCount);
        Assert.Equal(typeof(int), reader.GetFieldType(0));
        Assert.False(await reader.ReadAsync(token));
        Assert.True(await reader.NextResultAsync(token));
        Assert.Equal(1, reader.FieldCount);
        Assert.Equal(typeof(string), reader.GetFieldType(0));
        Assert.False(await reader.ReadAsync(token));
    });

    [Fact]
    public Task ErrorAfterEarlierResultSurfacesServerRejectionAndKeepsSessionSynchronized() => Run(async (stream, token) =>
    {
        Assert.Equal("SELECT 1; SELECT bad", await ReadQueryAsync(stream, token));
        await stream.WriteAsync(Join(
            Description(1, uint.MaxValue, 4), Row(["1"]), Tag("SELECT 1"),
            Frame('E', Encoding.ASCII.GetBytes("SERROR\0VERROR\0C23505\0Mduplicate\0\0")), Ready()), token);
        var frames = await ReadExtended(stream, token);
        Assert.Contains("SELECT 42\0", Encoding.UTF8.GetString(frames[0]));
        await stream.WriteAsync(Value("42"), token);
    }, async (connection, token) =>
    {
        using var command = new KingbaseCommand("SELECT 1; SELECT bad", connection);
        var error = await Assert.ThrowsAsync<KingbaseException>(() => command.ExecuteReaderAsync(token));
        Assert.Equal("23505", error.SqlState);
        Assert.Equal(ConnectionState.Open, connection.State);
        using var followUp = new KingbaseCommand("SELECT 42", connection);
        Assert.Equal(42, await followUp.ExecuteScalarAsync(token));
    });
}
