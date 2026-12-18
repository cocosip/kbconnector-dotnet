using KingbaseConnector;
using System.Text;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E238 LIVE: typed binary COPY for catalog-named array, composite, range and enum columns.</summary>
public sealed class ComplexBinaryCopyLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    public Task ComplexBinaryCopyRoundTripsArrays(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await Execute(connection, "CREATE TEMPORARY TABLE kb_complex_copy_array (a int4[], t text[])", token);
        using (var input = await connection.BeginBinaryImportByTypeNameAsync(
            "COPY kb_complex_copy_array FROM STDIN (FORMAT BINARY)",
            ["pg_catalog.int4[]", "pg_catalog.text[]"], token))
        {
            await input.WriteRowAsync([new[] { 1, 2 }, new string?[] { "a", null, "NULL" }], token);
            await input.WriteRowAsync([Array.Empty<int>(), new string?[] { "b,c" }], token);
            await input.WriteRowAsync([new int[2, 2] { { 1, 2 }, { 3, 4 } }, new string?[2, 1] { { "x" }, { null } }], token);
            Assert.Equal(3UL, await input.CompleteAsync(token));
        }
        using var output = await connection.BeginBinaryExportByTypeNameAsync(
            "COPY kb_complex_copy_array TO STDOUT (FORMAT BINARY)",
            ["pg_catalog.int4[]", "pg_catalog.text[]"], token);
        var first = Assert.IsType<object[]>(await output.ReadRowAsync(token));
        Assert.Equal(new[] { 1, 2 }, Assert.IsType<int[]>(first[0]));
        Assert.Equal(new string?[] { "a", null, "NULL" }, Assert.IsType<string[]>(first[1]));
        var second = Assert.IsType<object[]>(await output.ReadRowAsync(token));
        Assert.Empty(Assert.IsType<int[]>(second[0]));
        Assert.Equal(new[] { "b,c" }, Assert.IsType<string[]>(second[1]));
        var third = Assert.IsType<object[]>(await output.ReadRowAsync(token));
        Assert.Equal(new int[2, 2] { { 1, 2 }, { 3, 4 } }, Assert.IsType<int[,]>(third[0]));
        Assert.Equal(new string?[2, 1] { { "x" }, { null } }, Assert.IsType<string[,]>(third[1]));
        Assert.Null(await output.ReadRowAsync(token));
    });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ComplexBinaryCopyRoundTripsRanges(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await Execute(connection, "CREATE TEMPORARY TABLE kb_complex_copy_range (r pg_catalog.int4range)", token);
        using (var input = await connection.BeginBinaryImportByTypeNameAsync(
            "COPY kb_complex_copy_range FROM STDIN (FORMAT BINARY)", ["pg_catalog.int4range"], token))
        {
            await input.WriteRowAsync([new KingbaseRange("1", "10", lowerInclusive: true, upperInclusive: false)], token);
            await input.WriteRowAsync([KingbaseRange.Empty], token);
            Assert.Equal(2UL, await input.CompleteAsync(token));
        }
        using var output = await connection.BeginBinaryExportByTypeNameAsync(
            "COPY kb_complex_copy_range TO STDOUT (FORMAT BINARY)", ["pg_catalog.int4range"], token);
        var first = Assert.IsType<object[]>(await output.ReadRowAsync(token));
        Assert.Equal(new KingbaseRange("1", "10", lowerInclusive: true, upperInclusive: false), first[0]);
        var second = Assert.IsType<object[]>(await output.ReadRowAsync(token));
        Assert.True(Assert.IsType<KingbaseRange>(second[0]).IsEmpty);
        Assert.Null(await output.ReadRowAsync(token));
    });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ComplexBinaryCopyRoundTripsCompositeColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        var schema = "kb_complex_copy_" + mode.ToString().ToLowerInvariant();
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
            await Execute(connection, "CREATE TEMPORARY TABLE kb_complex_copy_composite (p " + schema + ".pair)", token);
            using (var input = await connection.BeginBinaryImportByTypeNameAsync(
                "COPY kb_complex_copy_composite FROM STDIN (FORMAT BINARY)", [schema + ".pair"], token))
            {
                await input.WriteRowAsync([new string?[] { "1", "x y" }], token);
                await input.WriteRowAsync([new string?[] { null, "q\"b\\ c" }], token);
                Assert.Equal(2UL, await input.CompleteAsync(token));
            }
            using var output = await connection.BeginBinaryExportByTypeNameAsync(
                "COPY kb_complex_copy_composite TO STDOUT (FORMAT BINARY)", [schema + ".pair"], token);
            var first = Assert.IsType<object[]>(await output.ReadRowAsync(token));
            Assert.Equal(new[] { "1", "x y" }, Assert.IsType<string[]>(first[0]));
            var second = Assert.IsType<object[]>(await output.ReadRowAsync(token));
            Assert.Equal(new[] { null, "q\"b\\ c" }, Assert.IsType<string[]>(second[0]));
            Assert.Null(await output.ReadRowAsync(token));
        }
        finally
        {
            await using var cleanup = new KingbaseConnection(settings.ConnectionString);
            await cleanup.OpenAsync(token);
            await Execute(cleanup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
        }
    });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    public Task ComplexBinaryCopyRoundTripsEnumColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        var schema = "kb_complex_copy_enum";
        await using (var setup = new KingbaseConnection(settings.ConnectionString))
        {
            await setup.OpenAsync(token);
            await Execute(setup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
            await Execute(setup, "CREATE SCHEMA " + schema, token);
            await Execute(setup, "CREATE TYPE " + schema + ".mood AS ENUM ('a', 'b,c')", token);
        }
        try
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            await Execute(connection, "CREATE TEMPORARY TABLE kb_complex_copy_enum (m " + schema + ".mood)", token);
            using (var input = await connection.BeginBinaryImportByTypeNameAsync(
                "COPY kb_complex_copy_enum FROM STDIN (FORMAT BINARY)", [schema + ".mood"], token))
            {
                await input.WriteRowAsync(["a"], token);
                await input.WriteRowAsync(["b,c"], token);
                Assert.Equal(2UL, await input.CompleteAsync(token));
            }
            using var output = await connection.BeginBinaryExportByTypeNameAsync(
                "COPY kb_complex_copy_enum TO STDOUT (FORMAT BINARY)", [schema + ".mood"], token);
            Assert.Equal("a", Assert.IsType<object[]>(await output.ReadRowAsync(token))[0]);
            Assert.Equal("b,c", Assert.IsType<object[]>(await output.ReadRowAsync(token))[0]);
            Assert.Null(await output.ReadRowAsync(token));
        }
        finally
        {
            await using var cleanup = new KingbaseConnection(settings.ConnectionString);
            await cleanup.OpenAsync(token);
            await Execute(cleanup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
        }
    });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    public Task ComplexBinaryCopyRoundTripsDomainColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        var schema = "kb_complex_copy_domain";
        await using (var setup = new KingbaseConnection(settings.ConnectionString))
        {
            await setup.OpenAsync(token);
            await Execute(setup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
            await Execute(setup, "CREATE SCHEMA " + schema, token);
            await Execute(setup, "CREATE DOMAIN " + schema + ".amount AS integer CHECK (VALUE > 0)", token);
        }
        try
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            await Execute(connection, "CREATE TEMPORARY TABLE kb_complex_copy_domain (d " + schema + ".amount)", token);
            using (var input = await connection.BeginBinaryImportByTypeNameAsync(
                "COPY kb_complex_copy_domain FROM STDIN (FORMAT BINARY)", [schema + ".amount"], token))
            {
                await input.WriteRowAsync([7], token);
                Assert.Equal(1UL, await input.CompleteAsync(token));
            }
            using var output = await connection.BeginBinaryExportByTypeNameAsync(
                "COPY kb_complex_copy_domain TO STDOUT (FORMAT BINARY)", [schema + ".amount"], token);
            Assert.Equal(7, Assert.IsType<object[]>(await output.ReadRowAsync(token))[0]);
            Assert.Null(await output.ReadRowAsync(token));
        }
        finally
        {
            await using var cleanup = new KingbaseConnection(settings.ConnectionString);
            await cleanup.OpenAsync(token);
            await Execute(cleanup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
        }
    });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    public Task ComplexBinaryCopyRoundTripsNativeIdentifierColumns(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await Execute(connection, "CREATE TEMPORARY TABLE kb_complex_copy_native (n pg_catalog.name, c pg_catalog.char, x pg_catalog.xid, d pg_catalog.cid, v pg_catalog.int2vector, o pg_catalog.oidvector, j pg_catalog.jsonpath, l pg_catalog.pg_lsn)", token);
        using (var input = await connection.BeginBinaryImportByTypeNameAsync(
            "COPY kb_complex_copy_native FROM STDIN (FORMAT BINARY)",
            ["pg_catalog.name", "pg_catalog.char", "pg_catalog.xid", "pg_catalog.cid", "pg_catalog.int2vector", "pg_catalog.oidvector", "pg_catalog.jsonpath", "pg_catalog.pg_lsn"], token))
        {
            await input.WriteRowAsync(["abc", "x", 3u, 4u, new short[] { 1, -2 }, new uint[] { 0, 4294967295 }, "$.\"a\"", "0/16B3748"], token);
            Assert.Equal(1UL, await input.CompleteAsync(token));
        }
        using var output = await connection.BeginBinaryExportByTypeNameAsync(
            "COPY kb_complex_copy_native TO STDOUT (FORMAT BINARY)",
            ["pg_catalog.name", "pg_catalog.char", "pg_catalog.xid", "pg_catalog.cid", "pg_catalog.int2vector", "pg_catalog.oidvector", "pg_catalog.jsonpath", "pg_catalog.pg_lsn"], token);
        var row = Assert.IsType<object[]>(await output.ReadRowAsync(token));
        Assert.Equal("abc", row[0]);
        Assert.Equal("x", row[1]);
        Assert.Equal(3u, row[2]);
        Assert.Equal(4u, row[3]);
        Assert.Equal(new short[] { 1, -2 }, Assert.IsType<short[]>(row[4]));
        Assert.Equal(new uint[] { 0, 4294967295 }, Assert.IsType<uint[]>(row[5]));
        Assert.Equal("$.\"a\"", row[6]);
        Assert.Equal("0/16B3748", row[7]);
        Assert.Null(await output.ReadRowAsync(token));
    });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task FieldLevelBinaryCopyStreamsRows(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await Execute(connection, "CREATE TEMPORARY TABLE kb_field_copy (b pg_catalog.bytea, t pg_catalog.text, n int4)", token);
        var data = Enumerable.Range(0, 70000).Select(i => (byte)(i % 251)).ToArray();
        using (var input = await connection.BeginBinaryImportByTypeNameAsync(
            "COPY kb_field_copy FROM STDIN (FORMAT BINARY)", ["pg_catalog.bytea", "pg_catalog.text", "int4"], token))
        {
            await input.BeginRowAsync(token);
            await input.WriteFieldAsync(new MemoryStream(data, writable: false), data.Length, token);
            await input.WriteFieldAsync("hello", token);
            await input.WriteFieldAsync(7, token);
            await input.EndRowAsync(token);
            await input.BeginRowAsync(token);
            await input.WriteFieldAsync(null, token);
            await input.WriteFieldAsync("next", token);
            await input.WriteFieldAsync(8, token);
            await input.EndRowAsync(token);
            Assert.Equal(2UL, await input.CompleteAsync(token));
        }
        using var output = await connection.BeginBinaryExportByTypeNameAsync(
            "COPY kb_field_copy TO STDOUT (FORMAT BINARY)", ["pg_catalog.bytea", "pg_catalog.text", "int4"], token);
        Assert.Equal(3, output.ColumnCount);
        var rows = new List<byte[]?[]>();
        while (true)
        {
            var row = new byte[]?[output.ColumnCount];
            var ended = false;
            for (var i = 0; i < output.ColumnCount; i++)
            {
                var field = await output.ReadFieldAsync(token);
                if (field is null)
                {
                    if (output.EndOfCopy) { ended = true; break; }
                    continue;
                }
                using var buffer = new MemoryStream();
                await field.CopyToAsync(buffer, token);
                row[i] = buffer.ToArray();
            }
            if (ended) break;
            rows.Add(row);
        }
        Assert.Equal(2, rows.Count);
        Assert.Equal(data, rows[0][0]);
        Assert.Equal("hello", Encoding.UTF8.GetString(rows[0][1]!));
        Assert.Equal(new byte[] { 0, 0, 0, 7 }, rows[0][2]);
        Assert.Null(rows[1][0]);
        Assert.Equal("next", Encoding.UTF8.GetString(rows[1][1]!));
        Assert.Equal(new byte[] { 0, 0, 0, 8 }, rows[1][2]);
        Assert.Equal(2UL, output.RowsCopied);
    });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    public Task TypedFieldStreamingEncodesComplexValues(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await Execute(connection, "CREATE TEMPORARY TABLE kb_typed_field_copy (a int4[], r pg_catalog.int4range)", token);
        var values = Enumerable.Range(0, 50000).ToArray();
        using (var input = await connection.BeginBinaryImportByTypeNameAsync(
            "COPY kb_typed_field_copy FROM STDIN (FORMAT BINARY)", ["pg_catalog.int4[]", "pg_catalog.int4range"], token))
        {
            await input.BeginRowAsync(token);
            await input.WriteFieldAsync(values, token);
            await input.WriteFieldAsync(new KingbaseRange("1", "10", lowerInclusive: true, upperInclusive: false), token);
            await input.EndRowAsync(token);
            Assert.Equal(1UL, await input.CompleteAsync(token));
        }
        using var output = await connection.BeginBinaryExportByTypeNameAsync(
            "COPY kb_typed_field_copy TO STDOUT (FORMAT BINARY)", ["pg_catalog.int4[]", "pg_catalog.int4range"], token);
        var row = Assert.IsType<object[]>(await output.ReadRowAsync(token));
        Assert.Equal(values, Assert.IsType<int[]>(row[0]));
        Assert.Equal(new KingbaseRange("1", "10", lowerInclusive: true, upperInclusive: false), row[1]);
    });

    static async Task Execute(KingbaseConnection connection, string sql, CancellationToken token)
    {
        using var command = new KingbaseCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}
