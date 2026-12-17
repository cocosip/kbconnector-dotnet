using System.Data;
using System.Text;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>Q13: sequential refcursor fetch returns before the command tail arrives.</summary>
public sealed class CursorStreamingFetchTests
{
    [Fact]
    public async Task FetchStreamingReturnsRowsBeforeTheServerCompletionTail()
    {
        var allowTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        (string Name, short Size)[] names = [("bool", 1), ("int2", 2), ("int4", 4), ("int8", 8), ("text", -1), ("bytea", -1)];
        var types = names.Select((type, index) => new PgTypeDescription(type.Name == "int4" ? uint.MaxValue : 9000 + (uint)index,
                90, type.Name, type.Size, 'b', 'U', 0, 0, 0, -1))
            .Append(new PgTypeDescription(8200, 90, "refcursor", -1, 'b', 'U', 0, 0, 0, -1)).ToArray();
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = client.GetStream();
            await Initialize(stream, guard.Token, catalogTypes: types);
            var call = await ReadExtended(stream, guard.Token);
            Assert.Contains("SELECT * FROM \"pg_temp\".\"make_cursor\"", Encoding.UTF8.GetString(call[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, 8200), Row(["cur1"]), Complete(), Ready()), guard.Token);

            var fetch = await ReadExtended(stream, guard.Token);
            Assert.Contains("FETCH FORWARD 2 FROM \"cur1\"", Encoding.UTF8.GetString(fetch[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, uint.MaxValue, 4), Row(["1"])), guard.Token);
            await allowTail.Task.WaitAsync(guard.Token);
            await stream.WriteAsync(Join(Row(["2"]), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);

        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("pg_temp.make_cursor", connection) { CommandType = CommandType.StoredProcedure };
        var output = new KingbaseParameter("c0", null) { Direction = ParameterDirection.Output, DataTypeName = "refcursor" };
        command.Parameters.Add(output);
        using (var parent = await command.ExecuteReaderAsync(guard.Token))
        {
            Assert.True(await parent.ReadAsync(guard.Token));
            Assert.IsType<KingbaseCursor>(output.Value);
        }
        var cursor = Assert.IsType<KingbaseCursor>(output.Value);
        Assert.True(cursor.IsValid);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cursor.FetchStreamingAsync(-1, guard.Token));
        using var reader = await cursor.FetchStreamingAsync(2, guard.Token);
        allowTail.SetResult();
        Assert.True(await reader.ReadAsync(guard.Token));
        Assert.Equal(1, reader.GetInt32(0));
        Assert.True(await reader.ReadAsync(guard.Token));
        Assert.Equal(2, reader.GetInt32(0));
        Assert.False(await reader.ReadAsync(guard.Token));
        reader.Close();
        connection.Close();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task BackwardCursorFetchesUseBackwardSqlAndStreaming()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        (string Name, short Size)[] names = [("bool", 1), ("int2", 2), ("int4", 4), ("int8", 8), ("text", -1), ("bytea", -1)];
        var types = names.Select((type, index) => new PgTypeDescription(type.Name == "int4" ? uint.MaxValue : 9000 + (uint)index,
                90, type.Name, type.Size, 'b', 'U', 0, 0, 0, -1))
            .Append(new PgTypeDescription(8200, 90, "refcursor", -1, 'b', 'U', 0, 0, 0, -1)).ToArray();
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = client.GetStream();
            await Initialize(stream, guard.Token, catalogTypes: types);
            var call = await ReadExtended(stream, guard.Token);
            Assert.Contains("SELECT * FROM \"pg_temp\".\"make_cursor\"", Encoding.UTF8.GetString(call[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, 8200), Row(["cur1"]), Complete(), Ready()), guard.Token);
            var backward = await ReadExtended(stream, guard.Token);
            Assert.Contains("FETCH BACKWARD 2 FROM \"cur1\"", Encoding.UTF8.GetString(backward[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, uint.MaxValue, 4), Row(["2"]), Row(["1"]), Complete(), Ready()), guard.Token);
            var all = await ReadExtended(stream, guard.Token);
            Assert.Contains("FETCH BACKWARD ALL FROM \"cur1\"", Encoding.UTF8.GetString(all[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, uint.MaxValue, 4), Row(["1"]), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);

        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("pg_temp.make_cursor", connection) { CommandType = CommandType.StoredProcedure };
        var output = new KingbaseParameter("c0", null) { Direction = ParameterDirection.Output, DataTypeName = "refcursor" };
        command.Parameters.Add(output);
        using (var parent = await command.ExecuteReaderAsync(guard.Token))
        {
            Assert.True(await parent.ReadAsync(guard.Token));
            Assert.IsType<KingbaseCursor>(output.Value);
        }
        var cursor = Assert.IsType<KingbaseCursor>(output.Value);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cursor.FetchBackwardAsync(-1, guard.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cursor.FetchBackwardStreamingAsync(-1, guard.Token));
        using (var reader = await cursor.FetchBackwardStreamingAsync(2, guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token)); Assert.Equal(2, reader.GetInt32(0));
            Assert.True(await reader.ReadAsync(guard.Token)); Assert.Equal(1, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        using (var reader = await cursor.FetchBackwardAsync(0, guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token)); Assert.Equal(1, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        connection.Close();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task AbsoluteFirstAndLastCursorFetchesUsePositioningSql()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        (string Name, short Size)[] names = [("bool", 1), ("int2", 2), ("int4", 4), ("int8", 8), ("text", -1), ("bytea", -1)];
        var types = names.Select((type, index) => new PgTypeDescription(type.Name == "int4" ? uint.MaxValue : 9000 + (uint)index,
                90, type.Name, type.Size, 'b', 'U', 0, 0, 0, -1))
            .Append(new PgTypeDescription(8200, 90, "refcursor", -1, 'b', 'U', 0, 0, 0, -1)).ToArray();
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = client.GetStream();
            await Initialize(stream, guard.Token, catalogTypes: types);
            var call = await ReadExtended(stream, guard.Token);
            Assert.Contains("SELECT * FROM \"pg_temp\".\"make_cursor\"", Encoding.UTF8.GetString(call[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, 8200), Row(["cur1"]), Complete(), Ready()), guard.Token);
            foreach (var (sql, value) in new[]
            {
                ("FETCH ABSOLUTE -2 FROM \"cur1\"", "3"), ("FETCH FIRST FROM \"cur1\"", "1"),
                ("FETCH LAST FROM \"cur1\"", "5"), ("FETCH ABSOLUTE 2 FROM \"cur1\"", "2"),
                ("FETCH FIRST FROM \"cur1\"", "1"), ("FETCH LAST FROM \"cur1\"", "5"),
                ("FETCH ABSOLUTE 0 FROM \"cur1\"", (string?)null)
            })
            {
                var fetch = await ReadExtended(stream, guard.Token);
                Assert.Contains(sql, Encoding.UTF8.GetString(fetch[0]), StringComparison.Ordinal);
                await stream.WriteAsync(value is null
                    ? Join(Frame('1'), Frame('2'), Description(1, uint.MaxValue, 4), Complete(), Ready())
                    : Join(Frame('1'), Frame('2'), Description(1, uint.MaxValue, 4), Row([value]), Complete(), Ready()), guard.Token);
            }
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);

        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("pg_temp.make_cursor", connection) { CommandType = CommandType.StoredProcedure };
        var output = new KingbaseParameter("c0", null) { Direction = ParameterDirection.Output, DataTypeName = "refcursor" };
        command.Parameters.Add(output);
        using (var parent = await command.ExecuteReaderAsync(guard.Token))
        {
            Assert.True(await parent.ReadAsync(guard.Token));
            Assert.IsType<KingbaseCursor>(output.Value);
        }
        var cursor = Assert.IsType<KingbaseCursor>(output.Value);
        using (var reader = await cursor.FetchAbsoluteStreamingAsync(-2, guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token)); Assert.Equal(3, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        using (var reader = await cursor.FetchFirstAsync(guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token)); Assert.Equal(1, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        using (var reader = await cursor.FetchLastStreamingAsync(guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token)); Assert.Equal(5, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        using (var reader = await cursor.FetchAbsoluteAsync(2, guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token)); Assert.Equal(2, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        using (var reader = await cursor.FetchFirstStreamingAsync(guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token)); Assert.Equal(1, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        using (var reader = await cursor.FetchLastAsync(guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token)); Assert.Equal(5, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        using (var reader = await cursor.FetchAbsoluteAsync(0, guard.Token))
            Assert.False(await reader.ReadAsync(guard.Token));
        connection.Close();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task HoldableCursorFetchesAndClosesAfterTransactionCompletion()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        (string Name, short Size)[] names = [("bool", 1), ("int2", 2), ("int4", 4), ("int8", 8), ("text", -1), ("bytea", -1)];
        var types = names.Select((type, index) => new PgTypeDescription(type.Name == "int4" ? uint.MaxValue : 9000 + (uint)index,
                90, type.Name, type.Size, 'b', 'U', 0, 0, 0, -1))
            .Append(new PgTypeDescription(8200, 90, "refcursor", -1, 'b', 'U', 0, 0, 0, -1)).ToArray();
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = client.GetStream();
            await Initialize(stream, guard.Token, catalogTypes: types);
            await SavepointExecutionTests.Limit(stream, guard.Token);
            var begin = await ReadExtended(stream, guard.Token);
            Assert.Contains("BEGIN ISOLATION LEVEL READ COMMITTED", Encoding.UTF8.GetString(begin[0]), StringComparison.Ordinal);
            await stream.WriteAsync(TransactionExecutionTests.Result("BEGIN", 'T'), guard.Token);
            var call = await ReadExtended(stream, guard.Token);
            Assert.Contains("SELECT * FROM \"pg_temp\".\"make_cursor\"", Encoding.UTF8.GetString(call[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, 8200), Row(["cur1"]), Complete(), Frame('Z', [(byte)'T'])), guard.Token);
            var commit = await ReadExtended(stream, guard.Token);
            Assert.Contains("COMMIT", Encoding.UTF8.GetString(commit[0]), StringComparison.Ordinal);
            await stream.WriteAsync(TransactionExecutionTests.Result("COMMIT", 'I'), guard.Token);
            var fetch = await ReadExtended(stream, guard.Token);
            Assert.Contains("FETCH FORWARD ALL FROM \"cur1\"", Encoding.UTF8.GetString(fetch[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, uint.MaxValue, 4), Row(["5"]), Complete(), Ready()), guard.Token);
            var streaming = await ReadExtended(stream, guard.Token);
            Assert.Contains("FETCH FORWARD 2 FROM \"cur1\"", Encoding.UTF8.GetString(streaming[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, uint.MaxValue, 4), Row(["4"]), Row(["3"]), Complete(), Ready()), guard.Token);
            var close = await ReadExtended(stream, guard.Token);
            Assert.Contains("CLOSE \"cur1\"", Encoding.UTF8.GetString(close[0]), StringComparison.Ordinal);
            await stream.WriteAsync(TransactionExecutionTests.Result("CLOSE CURSOR", 'I'), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);

        await connection.OpenAsync(guard.Token);
        using var transaction = await connection.BeginTransactionAsync(guard.Token);
        using var command = new KingbaseCommand("pg_temp.make_cursor", connection) { CommandType = CommandType.StoredProcedure };
        var output = new KingbaseParameter("c0", null) { Direction = ParameterDirection.Output, DataTypeName = "refcursor" };
        command.Parameters.Add(output);
        KingbaseCursor cursor;
        using (var parent = await command.ExecuteReaderAsync(guard.Token))
        {
            Assert.True(await parent.ReadAsync(guard.Token));
            cursor = Assert.IsType<KingbaseCursor>(output.Value);
        }
        Assert.True(cursor.IsValid);
        Assert.True(cursor.IsHoldableValid);
        await transaction.CommitAsync(guard.Token);
        Assert.False(cursor.IsValid);
        Assert.True(cursor.IsHoldableValid);
        using (var reader = await cursor.FetchHoldableAsync(0, guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token)); Assert.Equal(5, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        using (var reader = await cursor.FetchHoldableStreamingAsync(2, guard.Token))
        {
            Assert.True(await reader.ReadAsync(guard.Token)); Assert.Equal(4, reader.GetInt32(0));
            Assert.True(await reader.ReadAsync(guard.Token)); Assert.Equal(3, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(guard.Token));
        }
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cursor.FetchHoldableBackwardAsync(-1, guard.Token));
        await cursor.CloseHoldableAsync(guard.Token);
        Assert.False(cursor.IsHoldableValid);
        await Assert.ThrowsAsync<InvalidOperationException>(() => cursor.FetchHoldableAsync(0, guard.Token));
        connection.Close();
        await peer.WaitAsync(guard.Token);
    }
}
