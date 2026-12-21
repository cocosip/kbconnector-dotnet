using System.Buffers.Binary;
using System.Data;
using System.Text;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;
using static KingbaseConnector.ProtocolTests.PublicPreparedTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>Q03/T09: opt-in binary result fields are converted through the catalog codecs.</summary>
public sealed class BinaryResultExecutionTests
{
    static byte[] I16(int value) => [(byte)(value >> 8), (byte)value];
    static byte[] I32(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
    static byte[] Description(params (string Name, uint Oid, short Size, short Format)[] columns) =>
        Frame('T', Join(I16(columns.Length), Join(columns.Select(column => Join(Encoding.UTF8.GetBytes(column.Name + "\0"),
            new byte[6], I32(unchecked((int)column.Oid)), I16(column.Size), I32(-1), I16(column.Format))).ToArray())));
    static byte[] Row(params byte[]?[] values) =>
        Frame('D', Join(I16(values.Length), Join(values.Select(value => value is null ? I32(-1) : Join(I32(value.Length), value)).ToArray())));
    static short[] ResultFormats(byte[] bind)
    {
        var offset = 5;
        while (bind[offset++] != 0) { }
        while (bind[offset++] != 0) { }
        var formats = BinaryPrimitives.ReadInt16BigEndian(bind.AsSpan(offset));
        offset += 2 + 2 * formats;
        var parameters = BinaryPrimitives.ReadInt16BigEndian(bind.AsSpan(offset)); offset += 2;
        for (var i = 0; i < parameters; i++)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(bind.AsSpan(offset)); offset += 4;
            if (length > 0) offset += length;
        }
        var count = BinaryPrimitives.ReadInt16BigEndian(bind.AsSpan(offset)); offset += 2;
        var result = new short[count];
        for (var i = 0; i < count; i++) result[i] = BinaryPrimitives.ReadInt16BigEndian(bind.AsSpan(offset + 2 * i));
        return result;
    }

    [Fact]
    public async Task BinaryResultsRequestFormatsAndDecodeInt4ByteaAndText() 
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token); using var stream = socket.GetStream();
            await Initialize(stream, guard.Token, catalogTypes:
            [
                new PgTypeDescription(9000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
                new PgTypeDescription(9001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(uint.MaxValue, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
                new PgTypeDescription(9005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1),
                new PgTypeDescription(19999, 91, "unsupported", -1, 'b', 'S', 0, 0, 0, -1, "public")
            ]);
            await ReadFrames(stream, "PDS", guard.Token);
            await stream.WriteAsync(Join(Frame('1'), Frame('t', I16(0)),
                Description(("c0", uint.MaxValue, 4, 0), ("c1", 9005, -1, 0), ("c2", 9004, -1, 0)), Ready()), guard.Token);
            var execution = await ReadExtended(stream, guard.Token);
            Assert.Equal(new short[] { 1, 1, 1 }, ResultFormats(execution[1]));
            await stream.WriteAsync(Join(Frame('1'), Frame('2'),
                Description(("c0", uint.MaxValue, 4, 1), ("c1", 9005, -1, 1), ("c2", 9004, -1, 1)),
                Row([0, 0, 0, 42], [0, 255, 65], Encoding.UTF8.GetBytes("hi")), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await Run(connection, guard.Token, async token =>
        {
            using var command = new KingbaseCommand("SELECT 42, '\\x00ff41'::pg_catalog.bytea, 'hi'::text", connection) { BinaryResults = true };
            using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(42, reader.GetInt32(0));
            Assert.Equal(new byte[] { 0, 255, 65 }, reader.GetFieldValue<byte[]>(1));
            Assert.Equal("hi", reader.GetString(2));
            Assert.False(await reader.ReadAsync(token));
        }, async () => await peer.WaitAsync(guard.Token));
    }

    [Fact]
    public async Task BinaryResultsLeaveUnsupportedColumnsOnTextFormat()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token); using var stream = socket.GetStream();
            await Initialize(stream, guard.Token, catalogTypes:
            [
                new PgTypeDescription(9000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
                new PgTypeDescription(9001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(uint.MaxValue, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
                new PgTypeDescription(9005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1),
                new PgTypeDescription(19999, 91, "unsupported", -1, 'b', 'S', 0, 0, 0, -1, "public")
            ]);
            await ReadFrames(stream, "PDS", guard.Token);
            await stream.WriteAsync(Join(Frame('1'), Frame('t', I16(0)),
                Description(("c0", uint.MaxValue, 4, 0), ("c1", 19999, -1, 0)), Ready()), guard.Token);
            var execution = await ReadExtended(stream, guard.Token);
            Assert.Equal(new short[] { 1, 0 }, ResultFormats(execution[1]));
            await stream.WriteAsync(Join(Frame('1'), Frame('2'),
                Description(("c0", uint.MaxValue, 4, 1), ("c1", 19999, -1, 0)),
                Row([0, 0, 0, 7], Encoding.UTF8.GetBytes("text")), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await Run(connection, guard.Token, async token =>
        {
            using var command = new KingbaseCommand("SELECT 7, 'text'::pg_catalog.text", connection) { BinaryResults = true };
            using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(7, reader.GetInt32(0));
            Assert.Equal("text", reader.GetString(1));
        }, async () => await peer.WaitAsync(guard.Token));
    }

    [Fact]
    public async Task BinaryResultsApplyToTableDirectAndStoredProcedureCommands()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token); using var stream = socket.GetStream();
            await Initialize(stream, guard.Token, catalogTypes:
            [
                new PgTypeDescription(9000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
                new PgTypeDescription(9001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(uint.MaxValue, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
                new PgTypeDescription(9005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1)
            ]);
            for (var round = 0; round < 2; round++)
            {
                await ReadFrames(stream, "PDS", guard.Token);
                await stream.WriteAsync(Join(Frame('1'), Frame('t', I16(0)),
                    Description(("c0", uint.MaxValue, 4, 0)), Ready()), guard.Token);
                var execution = await ReadExtended(stream, guard.Token);
                Assert.Equal(new short[] { 1 }, ResultFormats(execution[1]));
                await stream.WriteAsync(Join(Frame('1'), Frame('2'),
                    Description(("c0", uint.MaxValue, 4, 1)),
                    Row([0, 0, 0, (byte)(42 + round)]), Complete(), Ready()), guard.Token);
            }
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await Run(connection, guard.Token, async token =>
        {
            using (var table = new KingbaseCommand("items", connection) { CommandType = CommandType.TableDirect, BinaryResults = true })
            {
                using var reader = await table.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(42, reader.GetInt32(0));
                Assert.False(await reader.ReadAsync(token));
            }
            using var routine = new KingbaseCommand("routine", connection) { CommandType = CommandType.StoredProcedure, BinaryResults = true };
            var output = new KingbaseParameter("c0", 0) { Direction = ParameterDirection.Output, DbType = DbType.Int32 };
            routine.Parameters.Add(output);
            await routine.ExecuteNonQueryAsync(token);
            Assert.Equal(43, Convert.ToInt32(output.Value));
        }, async () => await peer.WaitAsync(guard.Token));
    }

    [Fact]
    public async Task StreamingBinaryResultsDecodeManyRowsWithSequentialAccess()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token); using var stream = socket.GetStream();
            await Initialize(stream, guard.Token, catalogTypes:
            [
                new PgTypeDescription(9000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
                new PgTypeDescription(9001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(uint.MaxValue, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
                new PgTypeDescription(9005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1)
            ]);
            await ReadFrames(stream, "PDS", guard.Token);
            await stream.WriteAsync(Join(Frame('1'), Frame('t', I16(0)),
                Description(("c0", uint.MaxValue, 4, 0), ("c1", 9004, -1, 0)), Ready()), guard.Token);
            var execution = await ReadExtended(stream, guard.Token);
            Assert.Equal(new short[] { 1, 1 }, ResultFormats(execution[1]));
            var frames = new List<byte[]> { Frame('1'), Frame('2'),
                Description(("c0", uint.MaxValue, 4, 1), ("c1", 9004, -1, 1)) };
            for (var i = 0; i < 128; i++)
                frames.Add(Row([(byte)(i >> 24), (byte)(i >> 16), (byte)(i >> 8), (byte)i], Encoding.UTF8.GetBytes("v" + i)));
            frames.Add(Complete()); frames.Add(Ready());
            await stream.WriteAsync(Join(frames.ToArray()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await Run(connection, guard.Token, async token =>
        {
            using var command = new KingbaseCommand("SELECT i, 'v'::text FROM t", connection) { BinaryResults = true };
            using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
            var count = 0;
            while (await reader.ReadAsync(token))
            {
                Assert.Equal(count, reader.GetInt32(0));
                Assert.Equal("v" + count, reader.GetString(1));
                count++;
            }
            Assert.Equal(128, count);
        }, async () => await peer.WaitAsync(guard.Token));
    }

    [Fact]
    public async Task StreamingBinaryResultsRejectMalformedField()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token); using var stream = socket.GetStream();
            await Initialize(stream, guard.Token, catalogTypes:
            [
                new PgTypeDescription(9000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
                new PgTypeDescription(9001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(uint.MaxValue, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
                new PgTypeDescription(9005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1)
            ]);
            await ReadFrames(stream, "PDS", guard.Token);
            await stream.WriteAsync(Join(Frame('1'), Frame('t', I16(0)),
                Description(("c0", uint.MaxValue, 4, 0)), Ready()), guard.Token);
            var execution = await ReadExtended(stream, guard.Token);
            Assert.Equal(new short[] { 1 }, ResultFormats(execution[1]));
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(("c0", uint.MaxValue, 4, 1)),
                Row([0, 0, 1]), Complete(), Ready()), guard.Token);
            try { Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token)); }
            catch (IOException) { /* A malformed field retires and aborts the session. */ }
        }, guard.Token);
        await Run(connection, guard.Token, async token =>
        {
            using var command = new KingbaseCommand("SELECT 1", connection) { BinaryResults = true };
            using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
            Assert.True(await reader.ReadAsync(token));
            await Assert.ThrowsAsync<IOException>(async () => await reader.GetFieldValueAsync<int>(0, token));
        }, async () => await peer.WaitAsync(guard.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BinaryResultsWithStreamingInputSendResultFormats(bool sequential)
    {
        var data = Enumerable.Range(0, 10000).Select(i => (byte)(i % 251)).ToArray();
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token); using var stream = socket.GetStream();
            await Initialize(stream, guard.Token, catalogTypes:
            [
                new PgTypeDescription(9000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
                new PgTypeDescription(9001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(uint.MaxValue, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
                new PgTypeDescription(9005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1)
            ]);
            await ReadFrames(stream, "PDS", guard.Token);
            await stream.WriteAsync(Join(Frame('1'), Frame('t', Join(I16(1), I32(9005))),
                Description(("c0", 9005, -1, 0), ("c1", uint.MaxValue, 4, 0)), Ready()), guard.Token);
            var execution = await ReadExtended(stream, guard.Token);
            Assert.Equal(new short[] { 1, 1 }, ResultFormats(execution[1]));
            await stream.WriteAsync(Join(Frame('1'), Frame('2'),
                Description(("c0", 9005, -1, 1), ("c1", uint.MaxValue, 4, 1)),
                Row(data, [0, 0, 0, 42]), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await Run(connection, guard.Token, async token =>
        {
            using var input = new StreamingInputTests.FragmentedStream(data);
            using var command = new KingbaseCommand("SELECT :b, CAST(42 AS INT)", connection) { BinaryResults = true };
            command.Parameters.Add(new KingbaseParameter("b", input) { DbType = DbType.Binary, Size = data.Length });
            using var reader = await command.ExecuteReaderAsync(
                sequential ? CommandBehavior.SequentialAccess : CommandBehavior.Default, token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(data, reader.GetFieldValue<byte[]>(0));
            Assert.Equal(42, reader.GetInt32(1));
            Assert.False(await reader.ReadAsync(token));
            Assert.False(input.WasDisposed);
        }, async () => await peer.WaitAsync(guard.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitlyPreparedBinaryResultsReuseTheHandle(bool sequential)
    {
        using var listener = Listen();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await Initialize(stream, guard.Token, catalogTypes:
            [
                new PgTypeDescription(9000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
                new PgTypeDescription(9001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(uint.MaxValue, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
                new PgTypeDescription(9005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1)
            ]);
            await ExpectPrepare(stream, "kbp_1", "SELECT $1", guard.Token, uint.MaxValue);
            await ReadFrames(stream, "PDS", guard.Token);
            await stream.WriteAsync(Join(Frame('1'), Frame('t', Join(I16(1), I32(unchecked((int)uint.MaxValue)))),
                Description(("c0", uint.MaxValue, 4, 0)), Ready()), guard.Token);
            var execution = await ReadFrames(stream, "BDES", guard.Token);
            Assert.Equal(new short[] { 1 }, ResultFormats(execution[0]));
            Assert.Contains("\0kbp_1\0", Encoding.UTF8.GetString(execution[0]));
            await stream.WriteAsync(Join(Frame('2'), Description(("c0", uint.MaxValue, 4, 1)),
                Row([0, 0, 0, 42]), Complete(), Ready()), guard.Token);
            await ExpectClose(stream, "kbp_1", guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await Run(connection, guard.Token, async token =>
        {
            using var command = new KingbaseCommand("SELECT :p", connection) { BinaryResults = true };
            command.Parameters.AddWithValue("p", 42);
            await command.PrepareAsync(token);
            using (var reader = await command.ExecuteReaderAsync(
                sequential ? CommandBehavior.SequentialAccess : CommandBehavior.Default, token))
            {
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(42, reader.GetInt32(0));
                Assert.False(await reader.ReadAsync(token));
            }
            await command.UnprepareAsync(token);
        }, async () => await peer.WaitAsync(guard.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticallyPreparedBinaryResultsSendFormatsThroughThePreparedBind(bool sequential)
    {
        using var listener = Listen();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var settings = Settings(listener);
        settings.MaxAutoPrepare = 1;
        settings.AutoPrepareMinUsages = 1;
        using var connection = new KingbaseConnection(settings.ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await Initialize(stream, guard.Token, catalogTypes:
            [
                new PgTypeDescription(9000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
                new PgTypeDescription(9001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(uint.MaxValue, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
                new PgTypeDescription(9004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
                new PgTypeDescription(9005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1)
            ]);
            await ReadFrames(stream, "PDS", guard.Token);
            await stream.WriteAsync(Join(Frame('1'), Frame('t', Join(I16(1), I32(unchecked((int)uint.MaxValue)))),
                Description(("c0", uint.MaxValue, 4, 0)), Ready()), guard.Token);
            await ExpectPrepare(stream, "kbp_1", "SELECT $1", guard.Token, uint.MaxValue);
            var execution = await ReadFrames(stream, "BDES", guard.Token);
            Assert.Equal(new short[] { 1 }, ResultFormats(execution[0]));
            Assert.Contains("\0kbp_1\0", Encoding.UTF8.GetString(execution[0]));
            await stream.WriteAsync(Join(Frame('2'), Description(("c0", uint.MaxValue, 4, 1)),
                Row([0, 0, 0, 42]), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await Run(connection, guard.Token, async token =>
        {
            using var command = new KingbaseCommand("SELECT :p", connection) { BinaryResults = true };
            command.Parameters.AddWithValue("p", 42);
            using var reader = await command.ExecuteReaderAsync(
                sequential ? CommandBehavior.SequentialAccess : CommandBehavior.Default, token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(42, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(token));
        }, async () => await peer.WaitAsync(guard.Token));
    }

    static async Task Run(KingbaseConnection connection, CancellationToken guard, Func<CancellationToken, Task> client, Func<Task> finish)
    {
        Exception? clientError = null;
        try { await connection.OpenAsync(guard); await client(guard); }
        catch (Exception error) { clientError = error; }
        finally { connection.Close(); }
        try { await finish(); }
        catch (Exception peerError) when (clientError is not null)
        { throw new InvalidOperationException("Both the client and the test peer failed.", new AggregateException(clientError, peerError)); }
        if (clientError is not null) throw clientError;
    }
}
