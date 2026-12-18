using KingbaseConnector;

namespace KingbaseConnector.IntegrationTests;

// E112/E113: a catalogued range exposes its boundaries as a CLR range value and network types keep their server text.
public sealed class RangeNetworkLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task RangeValuesExposeTheirBoundaries(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            await using var connection = await Open(settings, token);
            // '(,5]' is canonicalized to '(,6)' for the discrete integer range, which is the server's own text.
            await using var command = new KingbaseCommand(
                "SELECT '[1,10)'::pg_catalog.int4range, 'empty'::pg_catalog.int4range, '(,5]'::pg_catalog.int4range, " +
                "'(,)'::pg_catalog.int4range, '[1.5,2.5)'::pg_catalog.numrange, " +
                "'[2024-01-01,2024-02-01)'::pg_catalog.daterange, NULL::pg_catalog.int4range", connection);
            await using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(typeof(KingbaseRange), reader.GetFieldType(0));
            Assert.Equal(typeof(KingbaseRange), reader.GetProviderSpecificFieldType(0));
            Assert.Equal("int4range", reader.GetDataTypeName(0));
            Assert.Equal(KingbaseRange.Parse("[1,10)"), Assert.IsType<KingbaseRange>(reader.GetValue(0)));
            Assert.Equal(new KingbaseRange("1", "10", lowerInclusive: true, upperInclusive: false), reader.GetValue(0));
            Assert.True(Assert.IsType<KingbaseRange>(reader.GetValue(1)).IsEmpty);
            var closedLower = Assert.IsType<KingbaseRange>(reader.GetValue(2));
            Assert.True(closedLower.IsLowerInfinite);
            Assert.Equal("6", closedLower.Upper);
            var unbounded = Assert.IsType<KingbaseRange>(reader.GetValue(3));
            Assert.True(unbounded.IsLowerInfinite);
            Assert.True(unbounded.IsUpperInfinite);
            Assert.Equal(new KingbaseRange("1.5", "2.5", lowerInclusive: true, upperInclusive: false), reader.GetValue(4));
            Assert.Equal(new KingbaseRange("2024-01-01", "2024-02-01", lowerInclusive: true, upperInclusive: false),
                reader.GetValue(5));
            Assert.True(reader.IsDBNull(6));
            Assert.Same(DBNull.Value, reader.GetValue(6));
            Assert.Throws<InvalidCastException>(() => reader.GetString(0));
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task RangeParametersRoundTripTheirValue(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            await using var connection = await Open(settings, token);
            await Execute(connection, "CREATE TEMPORARY TABLE kb_t22_range (id pg_catalog.int4, r pg_catalog.int4range)", token);
            await using (var insert = new KingbaseCommand("INSERT INTO kb_t22_range VALUES (1, :r)", connection))
            {
                insert.Parameters.Add(new KingbaseParameter("r", new KingbaseRange("1", "10", lowerInclusive: true, upperInclusive: false))
                { DataTypeName = "pg_catalog.int4range" });
                Assert.Equal(1, await insert.ExecuteNonQueryAsync(token));
            }
            await Execute(connection, "INSERT INTO kb_t22_range VALUES (2, NULL)", token);
            await using var select = new KingbaseCommand(
                "SELECT r::text, r IS NOT NULL FROM kb_t22_range ORDER BY id", connection);
            await using var reader = await select.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("[1,10)", reader.GetString(0));
            Assert.True(reader.GetBoolean(1));
            Assert.True(await reader.ReadAsync(token));
            Assert.True(reader.IsDBNull(0));
            Assert.False(reader.GetBoolean(1));
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task DeclaredRangeSubtypesKeepTheSameBoundaries(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            var schema = "kb_range_" + mode.ToString().ToLowerInvariant();
            await using (var setup = await Open(settings, token))
            {
                await Execute(setup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
                await Execute(setup, "CREATE SCHEMA " + schema, token);
                await Execute(setup, "CREATE TYPE " + schema + ".textrange AS RANGE (subtype = text)", token);
            }
            try
            {
                // A declared type is catalogued only for a session opened after it exists.
                await using var connection = await Open(settings, token);
                await using var command = new KingbaseCommand(
                    "SELECT '[\"a,b\",\"c\"\"d\")'::" + schema + ".textrange, 'empty'::" + schema + ".textrange", connection);
                await using var reader = await command.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(typeof(KingbaseRange), reader.GetFieldType(0));
                Assert.Equal("textrange", reader.GetDataTypeName(0));
                Assert.Equal(new KingbaseRange("a,b", "c\"d", lowerInclusive: true, upperInclusive: false), reader.GetValue(0));
                Assert.True(Assert.IsType<KingbaseRange>(reader.GetValue(1)).IsEmpty);
            }
            finally
            {
                await using var cleanup = await Open(settings, token);
                await Execute(cleanup, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
            }
        });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task NetworkTypesKeepTheirServerText(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            await using var connection = await Open(settings, token);
            {
                await using var command = new KingbaseCommand(
                    "SELECT '192.168.1.5'::pg_catalog.inet, '192.168.1.5/24'::pg_catalog.inet, " +
                    "'192.168.1.0/24'::pg_catalog.cidr, '08:00:2b:01:02:03'::pg_catalog.macaddr, " +
                    "'08:00:2b:01:02:03:04:05'::pg_catalog.macaddr8, NULL::pg_catalog.inet", connection);
                await using var reader = await command.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(typeof(string), reader.GetFieldType(0));
                Assert.Equal(typeof(KingbaseInet), reader.GetProviderSpecificFieldType(0));
                Assert.Equal(typeof(KingbaseMacAddress), reader.GetProviderSpecificFieldType(3));
                Assert.Equal("inet", reader.GetDataTypeName(0));
                // The raw inet output omits an all-bits prefix; only the explicit text cast adds '/32'.
                Assert.Equal("192.168.1.5", reader.GetString(0));
                Assert.Equal("192.168.1.5", Assert.IsType<KingbaseInet>(reader.GetProviderSpecificValue(0)).Text);
                Assert.Equal("192.168.1.5", reader.GetFieldValue<KingbaseInet>(0).Text);
                Assert.Equal("192.168.1.5/24", reader.GetString(1));
                Assert.Equal("cidr", reader.GetDataTypeName(2));
                Assert.Equal("192.168.1.0/24", reader.GetString(2));
                Assert.Equal("08:00:2b:01:02:03", reader.GetString(3));
                Assert.Equal("08:00:2b:01:02:03:04:05", reader.GetString(4));
                Assert.True(reader.IsDBNull(5));
            }

            // The server owns the network grammar; a rejected value must not retire the session.
            await using var invalid = new KingbaseCommand("SELECT '300.1.1.1'::pg_catalog.inet", connection);
            Assert.Equal("22P02", (await Assert.ThrowsAsync<KingbaseException>(() => invalid.ExecuteScalarAsync(token))).SqlState);
            await using var recovery = new KingbaseCommand("SELECT 1", connection);
            Assert.Equal(1, await recovery.ExecuteScalarAsync(token));
        });

    static async Task Execute(KingbaseConnection connection, string sql, CancellationToken token)
    {
        await using var command = new KingbaseCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    static async Task<KingbaseConnection> Open(KingbaseConnectionStringBuilder settings, CancellationToken token)
    {
        var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        return connection;
    }
}
