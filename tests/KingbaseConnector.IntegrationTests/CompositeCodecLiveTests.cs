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
