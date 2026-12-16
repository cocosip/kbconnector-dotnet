namespace KingbaseConnector.IntegrationTests;

/// <summary>E136: provider network values bind and round-trip in all four modes.</summary>
public sealed class NetworkValueLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task NetworkValuesRoundTripThroughTypedParameters(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            await using var command = new KingbaseCommand(
                "SELECT (:i)::pg_catalog.inet::pg_catalog.text, (:c)::pg_catalog.cidr::pg_catalog.text, " +
                "(:m)::pg_catalog.macaddr::pg_catalog.text, (:n)::pg_catalog.macaddr8::pg_catalog.text", connection);
            command.Parameters.Add(new KingbaseParameter("i", new KingbaseInet("192.168.1.5/24")));
            command.Parameters.Add(new KingbaseParameter("c", new KingbaseInet("192.168.1.0/24")) { KingbaseDbType = KingbaseDbType.Cidr });
            command.Parameters.Add(new KingbaseParameter("m", new KingbaseMacAddress("08:00:2b:01:02:03")));
            command.Parameters.Add(new KingbaseParameter("n", new KingbaseMacAddress("08:00:2b:01:02:03:04:05")));
            await using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("192.168.1.5/24", reader.GetString(0));
            Assert.Equal("192.168.1.0/24", reader.GetString(1));
            Assert.Equal("08:00:2b:01:02:03", reader.GetString(2));
            Assert.Equal("08:00:2b:01:02:03:04:05", reader.GetString(3));
            Assert.False(await reader.ReadAsync(token));
        });
}
