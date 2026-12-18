using KingbaseConnector;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E110 LIVE acceptance: a declared composite exposes its field texts.</summary>
public sealed class CompositeCodecLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task DeclaredCompositeValuesExposeTheirFieldTexts(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        var schema = "kb_composite_" + mode.ToString().ToLowerInvariant();
        await using (var setup = new KingbaseConnection(settings.ConnectionString))
        {
            await setup.OpenAsync(token);
            await Scalar(setup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
            await Scalar(setup, "CREATE SCHEMA " + schema, token);
            await Scalar(setup, "CREATE TYPE " + schema + ".pair AS (a integer, b varchar(20))", token);
        }
        try
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var command = new KingbaseCommand(
                "SELECT ROW(1, 'x y')::" + schema + ".pair AS value, ROW(2, NULL)::" + schema + ".pair AS null_value", connection);
            using (var reader = await command.ExecuteReaderAsync(token))
            {
                Assert.Equal(typeof(string[]), reader.GetFieldType(0));
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(new[] { "1", "x y" }, Assert.IsType<string[]>(reader.GetValue(0)));
                Assert.Equal(new[] { "2", null }, Assert.IsType<string[]>(reader.GetValue(1)));
            }
            // A value read from a declared composite can be bound back as the same declared type.
            foreach (var fields in new[] { new[] { "7", "q\"b\\ c" }, new[] { "8", null }, new[] { "-3", "" } })
            {
                using var roundTrip = new KingbaseCommand("SELECT @p AS value", connection);
                roundTrip.Parameters.Add(new KingbaseParameter("p", fields) { DataTypeName = schema + ".pair" });
                using var reader = await roundTrip.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(fields, Assert.IsType<string[]>(reader.GetValue(0)));
            }
            using var provider = new KingbaseCommand(
                mode == KingbaseCompatibilityMode.SqlServer
                    ? "SELECT ROW(1, 'x y')::" + schema + ".pair AS value"
                    : "SELECT ROW(1, 'x y')::" + schema + ".pair AS value, " +
                      "ARRAY[ROW(1, 'a,b')::" + schema + ".pair, ROW(2, NULL)::" + schema + ".pair] AS values",
                connection);
            using (var reader = await provider.ExecuteReaderAsync(token))
            {
                Assert.True(await reader.ReadAsync(token));
                var composite = Assert.IsType<KingbaseComposite>(reader.GetFieldValue<KingbaseComposite>(0));
                Assert.Equal(2, composite.FieldCount);
                Assert.Equal("1", composite.Fields[0].Text);
                Assert.Equal("x y", composite.Fields[1].Text);
                Assert.Equal(1, composite.GetFieldValue<int>(0));
                Assert.Equal("x y", composite.GetFieldValue<string>("b"));
                if (mode != KingbaseCompatibilityMode.SqlServer)
                {
                    var array = Assert.IsType<KingbaseComposite[]>(reader.GetFieldValue<KingbaseComposite[]>(1));
                    Assert.Equal(2, array.Length);
                    Assert.Equal("a,b", array[0].Fields[1].Text);
                    Assert.Null(array[1].Fields[1].Text);
                }
            }
        }
        finally
        {
            await using var cleanup = new KingbaseConnection(settings.ConnectionString);
            await cleanup.OpenAsync(token);
            await Scalar(cleanup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
        }
    });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task NestedCompositeAndNullArrayElementsDecode(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        var schema = "kb_composite_nested_" + mode.ToString().ToLowerInvariant();
        var includeArray = mode != KingbaseCompatibilityMode.SqlServer;
        await using (var setup = new KingbaseConnection(settings.ConnectionString))
        {
            await setup.OpenAsync(token);
            await Scalar(setup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
            await Scalar(setup, "CREATE SCHEMA " + schema, token);
            await Scalar(setup, "CREATE TYPE " + schema + ".pair AS (a integer, b varchar(20))", token);
            await Scalar(setup, "CREATE TYPE " + schema + ".outer_t AS (p " + schema + ".pair" +
                (includeArray ? ", xs " + schema + ".pair[]" : "") + ")", token);
        }
        try
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var command = new KingbaseCommand(
                includeArray
                    ? "SELECT ROW(ROW(1,'a')::" + schema + ".pair, ARRAY[ROW(2,'b')::" + schema + ".pair, NULL]::" + schema + ".pair[])::" + schema + ".outer_t AS value"
                    : "SELECT ROW(ROW(1,'a')::" + schema + ".pair)::" + schema + ".outer_t AS value",
                connection);
            using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            var value = reader.GetFieldValue<KingbaseComposite>(0);
            Assert.Equal(includeArray ? 2 : 1, value.FieldCount);
            var nested = value.GetFieldValue<KingbaseComposite>("p");
            Assert.Equal(1, nested.GetFieldValue<int>(0));
            Assert.Equal("a", nested.GetFieldValue<string>(1));
            if (includeArray)
            {
                var array = value.GetFieldValue<KingbaseComposite[]>("xs");
                Assert.Equal(2, array.Length);
                Assert.Equal(2, array[0].GetFieldValue<int>(0));
                Assert.Null(array[1]);
                await reader.DisposeAsync();
                using var bind = new KingbaseCommand("SELECT @p AS value", connection);
                bind.Parameters.Add(new KingbaseParameter("p", array) { DataTypeName = schema + ".pair[]" });
                using var boundReader = await bind.ExecuteReaderAsync(token);
                Assert.True(await boundReader.ReadAsync(token));
                var roundTrip = boundReader.GetFieldValue<KingbaseComposite[]>(0);
                Assert.Equal(2, roundTrip.Length);
                Assert.Equal(2, roundTrip[0].GetFieldValue<int>(0));
                Assert.Null(roundTrip[1]);
            }
        }
        finally
        {
            await using var cleanup = new KingbaseConnection(settings.ConnectionString);
            await cleanup.OpenAsync(token);
            await Scalar(cleanup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
        }
    });

    static async Task Scalar(KingbaseConnection connection, string sql, CancellationToken token)
    {
        using var command = new KingbaseCommand(sql, connection);
        await command.ExecuteScalarAsync(token);
    }
}
