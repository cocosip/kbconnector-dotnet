using System.Data;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E97: CommandType.StoredProcedure builds a PG-wire function call and maps output columns back to parameters.</summary>
public sealed class StoredProcedureTests
{
    // The loopback catalog assigns int4 the OID 6002 (bool/int2/int4/int8/text/bytea => 6000..6005).
    const uint Int4 = 6002;
    static byte[] NamedDescription(string name, uint typeOid, short size) => Frame('T', Join([(byte)0, (byte)1],
        Join(Encoding.UTF8.GetBytes(name + "\0"), new byte[6], Int32(unchecked((int)typeOid)),
            [(byte)(size >> 8), (byte)size], Int32(-1), [(byte)0, (byte)0])));

    [Fact]
    public async Task CallIsQuotedSchemaQualifiedAndReferencesOnlyInputArguments()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            try
            {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            var frames = await ReadExtended(stream, guard.Token);
            var parse = Encoding.UTF8.GetString(frames[0]);
            Assert.Contains("SELECT * FROM \"pg_temp\".\"Add\"($1, $2)", parse, StringComparison.Ordinal);
            await stream.WriteAsync(Value("0"), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }
            catch (Exception debug) { System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "proc-debug.txt"), debug.ToString() + Environment.NewLine); throw; }
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("pg_temp.Add", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddWithValue("left", 1);
        command.Parameters.AddWithValue("right", 2);
        command.Parameters.Add(new KingbaseParameter { ParameterName = "c0", Direction = ParameterDirection.Output });
        await command.ExecuteNonQueryAsync(guard.Token);
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task OmittedDefaultInputsAreNotBoundOrSentInRoutineSql()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            var frames = await ReadExtended(stream, guard.Token);
            var parse = Encoding.UTF8.GetString(frames[0]);
            Assert.Contains("SELECT * FROM \"pg_temp\".\"defaults\"($1)", parse, StringComparison.Ordinal);
            Assert.DoesNotContain("$2", parse, StringComparison.Ordinal);
            await stream.WriteAsync(Value("0"), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("pg_temp.defaults", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add(new KingbaseParameter("required", 1) { DataTypeName = "pg_catalog.int4" });
        var optional = new KingbaseParameter("optional", DBNull.Value) { DataTypeName = "pg_catalog.int4", UseDefault = true };
        command.Parameters.Add(optional);
        await command.ExecuteNonQueryAsync(guard.Token);
        Assert.True(optional.UseDefault);
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task OutputParameterReadsTheReturnedColumnByName()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            try
            {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            // The parameter's catalog type travels in the Parse frame; describing the output with it keeps the
            // case independent of the loopback fixture's OID numbering.
            var frames = await ReadExtended(stream, guard.Token);
            var parse = frames[0];
            var typeOid = (uint)((parse[^4] << 24) | (parse[^3] << 16) | (parse[^2] << 8) | parse[^1]);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), NamedDescription("total", typeOid, 4), Row(["12"]), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }
            catch (Exception debug) { System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "proc-debug.txt"), debug.ToString() + Environment.NewLine); throw; }
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("pg_temp.sum", connection) { CommandType = CommandType.StoredProcedure };
        var total = new KingbaseParameter { ParameterName = "total", Direction = ParameterDirection.InputOutput, Value = 5 };
        command.Parameters.Add(total);
        await command.ExecuteNonQueryAsync(guard.Token);
        Assert.Equal(12, total.Value);
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task MissingOutputColumnAndReturnValueDirectionAreRejected()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            try
            {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await ReadExtended(stream, guard.Token);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, Int4, 4), Row(["12"]), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }
            catch (Exception debug) { System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "proc-debug.txt"), debug.ToString() + Environment.NewLine); throw; }
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var missing = new KingbaseCommand("pg_temp.sum", connection) { CommandType = CommandType.StoredProcedure };
        missing.Parameters.Add(new KingbaseParameter { ParameterName = "unknown", Direction = ParameterDirection.Output });
        await Assert.ThrowsAsync<InvalidOperationException>(() => missing.ExecuteNonQueryAsync(guard.Token));
        using var returned = new KingbaseCommand("pg_temp.sum", connection) { CommandType = CommandType.StoredProcedure };
        returned.Parameters.Add(new KingbaseParameter { ParameterName = "result", Direction = ParameterDirection.ReturnValue });
        await Assert.ThrowsAsync<NotSupportedException>(() => returned.ExecuteNonQueryAsync(guard.Token));
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task NoOutputRowPreservesCallerValuesAndKeepsTheSessionUsable()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await ReadExtended(stream, guard.Token);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, Int4, 4),
                Frame('C', Encoding.ASCII.GetBytes("SELECT 0\0")), Ready()), guard.Token);
            await ReadExtended(stream, guard.Token);
            await stream.WriteAsync(Value("42"), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var missing = new KingbaseCommand("pg_temp.sum", connection) { CommandType = CommandType.StoredProcedure };
        var output = new KingbaseParameter { ParameterName = "total", Direction = ParameterDirection.Output, Value = 7 };
        missing.Parameters.Add(output);
        await Assert.ThrowsAsync<InvalidOperationException>(() => missing.ExecuteNonQueryAsync(guard.Token));
        Assert.Equal(7, output.Value);
        using var next = new KingbaseCommand("SELECT 42", connection);
        Assert.Equal(42, await next.ExecuteScalarAsync(guard.Token));
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task TableDirectQuotesItsNameAndReturnsTheTableRows()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            var frames = await ReadExtended(stream, guard.Token);
            Assert.Contains("SELECT * FROM \"pg_temp\".\"Items\"\"x\"\0", Encoding.UTF8.GetString(frames[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Value("42"), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("pg_temp.Items\"x", connection) { CommandType = CommandType.TableDirect };
        Assert.Equal(42, await command.ExecuteScalarAsync(guard.Token));
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task TableDirectRejectsParametersAndNamesWithMoreThanTwoParts()
    {
        using var connection = new KingbaseConnection("Host=localhost;Database=test;Username=test");
        using var parameter = new KingbaseCommand("pg_temp.items", connection) { CommandType = CommandType.TableDirect };
        parameter.Parameters.AddWithValue("p", 1);
        await Assert.ThrowsAsync<NotSupportedException>(() => parameter.ExecuteScalarAsync());
        foreach (var name in new[] { "a.b.c", ".items", "pg_temp.", "pg_temp . items" })
        {
            using var invalid = new KingbaseCommand(name, connection) { CommandType = CommandType.TableDirect };
            await Assert.ThrowsAsync<ArgumentException>(() => invalid.ExecuteScalarAsync());
        }
        using var empty = new KingbaseCommand("", connection) { CommandType = CommandType.TableDirect };
        await Assert.ThrowsAsync<InvalidOperationException>(() => empty.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ProcedureRejectionRetriesOnceAsCall()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            var first = await ReadExtended(stream, guard.Token);
            Assert.Contains("SELECT * FROM \"pg_temp\".\"kbc_proc\"($1)", Encoding.UTF8.GetString(first[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Join(Frame('E', Encoding.ASCII.GetBytes("SERROR\0C42809\0Mprivate-error\0\0")), Ready()), guard.Token);
            var second = await ReadExtended(stream, guard.Token);
            var parse = second[0];
            Assert.Contains("CALL \"pg_temp\".\"kbc_proc\"($1)", Encoding.UTF8.GetString(parse), StringComparison.Ordinal);
            var typeOid = (uint)((parse[^4] << 24) | (parse[^3] << 16) | (parse[^2] << 8) | parse[^1]);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), NamedDescription("x", typeOid, 4), Row(["42"]), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("pg_temp.kbc_proc", connection) { CommandType = CommandType.StoredProcedure };
        var value = new KingbaseParameter { ParameterName = "x", Direction = ParameterDirection.InputOutput, Value = 21 };
        command.Parameters.Add(value);
        await command.ExecuteNonQueryAsync(guard.Token);
        Assert.Equal(42, value.Value);
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task CallRejectionSurfacesWithoutASecondRetry()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await ReadExtended(stream, guard.Token);
            await stream.WriteAsync(Join(Frame('E', Encoding.ASCII.GetBytes("SERROR\0C42809\0Mprivate-error\0\0")), Ready()), guard.Token);
            var second = await ReadExtended(stream, guard.Token);
            Assert.Contains("CALL ", Encoding.UTF8.GetString(second[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Join(Frame('E', Encoding.ASCII.GetBytes("SERROR\0C42809\0Mprivate-error\0\0")), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("pg_temp.kbc_proc", connection) { CommandType = CommandType.StoredProcedure };
        var error = await Assert.ThrowsAsync<KingbaseException>(() => command.ExecuteNonQueryAsync(guard.Token));
        Assert.Equal("42809", error.SqlState);
        connection.Close(); await peer.WaitAsync(guard.Token);
    }
}
