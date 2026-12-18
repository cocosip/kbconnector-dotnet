using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E236 LIVE: binary result fields for arrays, declared composites, ranges and enum labels.</summary>
public sealed class ComplexBinaryResultLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    public Task BinaryResultsDecodeArrayColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using var command = new KingbaseCommand(
            "SELECT ARRAY['a','b b'], ARRAY[]::int4[], '[2:3]={1,2}'::int4[], " +
            "CAST(ARRAY[NULL,'a','NULL','b,c'] AS text[]), ARRAY[[1,2],[3,4]], " +
            "'[1:2][1:2]={{1,2},{3,4}}'::int4[], '{{a,NULL},{b,c}}'::text[]", connection) { BinaryResults = true };
        using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(new[] { "a", "b b" }, Assert.IsType<string[]>(reader.GetValue(0)));
        Assert.Empty(Assert.IsType<int[]>(reader.GetValue(1)));
        Assert.Equal(new[] { 1, 2 }, Assert.IsType<int[]>(reader.GetValue(2)));
        Assert.Equal(new string?[] { null, "a", "NULL", "b,c" }, Assert.IsType<string[]>(reader.GetValue(3)));
        Assert.Equal(new int[,] { { 1, 2 }, { 3, 4 } }, Assert.IsType<int[,]>(reader.GetValue(4)));
        Assert.Equal(new int[,] { { 1, 2 }, { 3, 4 } }, Assert.IsType<int[,]>(reader.GetValue(5)));
        Assert.Equal(new string?[,] { { "a", null }, { "b", "c" } }, Assert.IsType<string[,]>(reader.GetValue(6)));
        Assert.False(await reader.ReadAsync(token));
    });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task BinaryResultsDecodeDeclaredCompositeColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        var schema = "kb_binary_result_" + mode.ToString().ToLowerInvariant();
        await using (var setup = new KingbaseConnection(settings.ConnectionString))
        {
            await setup.OpenAsync(token);
            await Execute(setup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
            await Execute(setup, "CREATE SCHEMA " + schema, token);
            await Execute(setup, "CREATE TYPE " + schema + ".pair AS (a integer, b varchar(20))", token);
        }
        try
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var command = new KingbaseCommand(
                "SELECT ROW(1, 'x y')::" + schema + ".pair, ROW(2, NULL)::" + schema + ".pair", connection) { BinaryResults = true };
            using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(new[] { "1", "x y" }, Assert.IsType<string[]>(reader.GetValue(0)));
            Assert.Equal(new[] { "2", null }, Assert.IsType<string[]>(reader.GetValue(1)));
            Assert.False(await reader.ReadAsync(token));
        }
        finally
        {
            await using var cleanup = new KingbaseConnection(settings.ConnectionString);
            await cleanup.OpenAsync(token);
            await Execute(cleanup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
        }
    });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task BinaryResultsDecodeRangeColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using var command = new KingbaseCommand(
            "SELECT '[1,10)'::pg_catalog.int4range, 'empty'::pg_catalog.int4range, " +
            "'(,)'::pg_catalog.int4range, '[1.5,2.5)'::pg_catalog.numrange, " +
            "'[2024-01-01,2024-02-01)'::pg_catalog.daterange, NULL::pg_catalog.int4range", connection) { BinaryResults = true };
        using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(KingbaseRange.Parse("[1,10)"), Assert.IsType<KingbaseRange>(reader.GetValue(0)));
        Assert.True(Assert.IsType<KingbaseRange>(reader.GetValue(1)).IsEmpty);
        var unbounded = Assert.IsType<KingbaseRange>(reader.GetValue(2));
        Assert.True(unbounded.IsLowerInfinite);
        Assert.True(unbounded.IsUpperInfinite);
        Assert.Equal(new KingbaseRange("1.5", "2.5", lowerInclusive: true, upperInclusive: false), reader.GetValue(3));
        Assert.Equal(new KingbaseRange("2024-01-01", "2024-02-01", lowerInclusive: true, upperInclusive: false), reader.GetValue(4));
        Assert.True(reader.IsDBNull(5));
    });

    [LiveFact]
    public Task MySqlBinaryResultsDecodeEnumColumns() => LiveProfile.Run(KingbaseCompatibilityMode.MySql, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using var command = new KingbaseCommand(
            "SELECT ROUTINE_TYPE, SQL_DATA_ACCESS, SECURITY_TYPE, SQL_MODE, ROUTINE_NAME " +
            "FROM information_schema.routines WHERE ROUTINE_NAME = 'now' LIMIT 1", connection) { BinaryResults = true };
        using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.False(reader.IsDBNull(0));
        Assert.False(reader.IsDBNull(1));
        Assert.False(reader.IsDBNull(2));
        Assert.False(reader.IsDBNull(3));
        Assert.Equal("now", reader.GetString(4));
    });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task BinaryResultsDecodeIntervalColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using var command = new KingbaseCommand(
            "SELECT CAST('1 day 02:03:04.5' AS interval), CAST('-1 mon -2 days -03:04:05.123456' AS interval), CAST('0' AS interval)",
            connection) { BinaryResults = true };
        using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal("P1DT2H3M4.5S", Assert.IsType<KingbaseInterval>(reader.GetValue(0)).ToString());
        Assert.Equal("P-1M-2DT-3H-4M-5.123456S", Assert.IsType<KingbaseInterval>(reader.GetValue(1)).ToString());
        Assert.Equal("PT0S", Assert.IsType<KingbaseInterval>(reader.GetValue(2)).ToString());
    });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task BatchBinaryResultsDecodeScalarColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using var batch = connection.CreateBatch();
        batch.BatchCommands.Add(new KingbaseBatchCommand("SELECT CAST(42 AS INT), CAST('hi' AS pg_catalog.text)") { BinaryResults = true });
        batch.BatchCommands.Add(new KingbaseBatchCommand("SELECT CAST(7 AS INT)") { BinaryResults = true });
        using var reader = await batch.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(42, reader.GetInt32(0));
        Assert.Equal("hi", reader.GetString(1));
        Assert.False(await reader.ReadAsync(token));
        Assert.True(await reader.NextResultAsync(token));
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(7, reader.GetInt32(0));
    });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task BinaryResultsDecodeAnonymousRecordColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using var command = new KingbaseCommand("SELECT ROW(1, 'x'), ROW(NULL, 'a b')", connection) { BinaryResults = true };
        using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(new[] { "1", "x" }, Assert.IsType<string[]>(reader.GetValue(0)));
        Assert.Equal(new[] { null, "a b" }, Assert.IsType<string[]>(reader.GetValue(1)));
    });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task StreamingBinaryResultsDecodeScalarColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using var command = new KingbaseCommand(
            "SELECT CAST(42 AS INT), CAST(:v AS pg_catalog.bytea), CAST('hi' AS pg_catalog.text)", connection) { BinaryResults = true };
        command.Parameters.AddWithValue("v", new byte[] { 0x00, 0xFF, 0x41 });
        using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(42, reader.GetInt32(0));
        Assert.Equal(new byte[] { 0x00, 0xFF, 0x41 }, reader.GetFieldValue<byte[]>(1));
        Assert.Equal("hi", reader.GetString(2));
        Assert.False(await reader.ReadAsync(token));
    });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task StreamingBatchBinaryResultsDecodeScalarColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using var batch = connection.CreateBatch();
        batch.BatchCommands.Add(new KingbaseBatchCommand("SELECT CAST(42 AS INT), CAST('hi' AS pg_catalog.text)") { BinaryResults = true });
        batch.BatchCommands.Add(new KingbaseBatchCommand("SELECT CAST(7 AS INT)") { BinaryResults = true });
        using var reader = await batch.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(42, reader.GetInt32(0));
        Assert.Equal("hi", reader.GetString(1));
        Assert.False(await reader.ReadAsync(token));
        Assert.True(await reader.NextResultAsync(token));
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal(7, reader.GetInt32(0));
    });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task BinaryResultsWithStreamingInputParameters(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        var data = Enumerable.Range(0, 10000).Select(i => (byte)(i % 251)).ToArray();
        foreach (var behavior in new[] { CommandBehavior.Default, CommandBehavior.SequentialAccess })
        {
            using var input = new MemoryStream(data, writable: false);
            using var command = new KingbaseCommand("SELECT :b, CAST(42 AS INT)", connection) { BinaryResults = true };
            command.Parameters.Add(new KingbaseParameter("b", input) { DbType = DbType.Binary, Size = data.Length });
            using var reader = await command.ExecuteReaderAsync(behavior, token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(data, reader.GetFieldValue<byte[]>(0));
            Assert.Equal(42, reader.GetInt32(1));
            Assert.False(await reader.ReadAsync(token));
        }
    });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task BatchBinaryResultsWithStreamingInputParameters(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        var data = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
        foreach (var behavior in new[] { CommandBehavior.Default, CommandBehavior.SequentialAccess })
        {
            using var input = new MemoryStream(data, writable: false);
            using var batch = connection.CreateBatch();
            var command = new KingbaseBatchCommand("SELECT :b, CAST(7 AS INT)") { BinaryResults = true };
            command.Parameters.Add(new KingbaseParameter("b", input) { DbType = DbType.Binary, Size = data.Length });
            batch.BatchCommands.Add(command);
            using var reader = await batch.ExecuteReaderAsync(behavior, token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(data, reader.GetFieldValue<byte[]>(0));
            Assert.Equal(7, reader.GetInt32(1));
            Assert.False(await reader.ReadAsync(token));
        }
    });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task StreamingBinaryResultsExposeFieldStreams(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        var data = Enumerable.Range(0, 12000).Select(i => (byte)(i % 251)).ToArray();
        using var command = new KingbaseCommand(
            "SELECT CAST(:v AS pg_catalog.bytea), CAST('hi' AS pg_catalog.text)", connection) { BinaryResults = true };
        command.Parameters.Add(new KingbaseParameter("v", data) { DbType = DbType.Binary });
        using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        Assert.True(await reader.ReadAsync(token));
        using (var stream = reader.GetStream(0))
        {
            using var received = new MemoryStream();
            await stream.CopyToAsync(received, token);
            Assert.Equal(data, received.ToArray());
        }
        using (var text = reader.GetTextReader(1)) Assert.Equal("hi", await text.ReadToEndAsync(token));
        Assert.False(await reader.ReadAsync(token));
    });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    public Task BinaryResultsDecodeNativeIdentifierColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using var command = new KingbaseCommand(
            "SELECT CAST('abc' AS pg_catalog.name), CAST('x' AS pg_catalog.char), CAST('1' AS pg_catalog.xid), CAST('2' AS pg_catalog.cid), " +
            "CAST('1 -2' AS pg_catalog.int2vector), CAST('0 4294967295' AS pg_catalog.oidvector), " +
            "CAST('$.\"a\"' AS pg_catalog.jsonpath), CAST('0/16B3748' AS pg_catalog.pg_lsn)",
            connection) { BinaryResults = true };
        using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal("abc", reader.GetString(0));
        Assert.Equal("x", reader.GetString(1));
        Assert.Equal(1u, reader.GetValue(2));
        Assert.Equal(2u, reader.GetValue(3));
        Assert.Equal(new short[] { 1, -2 }, Assert.IsType<short[]>(reader.GetValue(4)));
        Assert.Equal(new uint[] { 0, 4294967295 }, Assert.IsType<uint[]>(reader.GetValue(5)));
        Assert.Equal("$.\"a\"", reader.GetString(6));
        Assert.Equal("0/16B3748", reader.GetString(7));
    });

    static async Task Execute(KingbaseConnection connection, string sql, CancellationToken token)
    {
        using var command = new KingbaseCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}
