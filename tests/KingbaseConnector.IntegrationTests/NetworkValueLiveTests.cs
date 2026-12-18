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
            {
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
            }

            // Cast the parameter results so the server reports network result columns rather than text.
            await using var provider = new KingbaseCommand(
                "SELECT (:i)::pg_catalog.inet, (:c)::pg_catalog.cidr, (:m)::pg_catalog.macaddr, (:n)::pg_catalog.macaddr8", connection);
            provider.Parameters.Add(new KingbaseParameter("i", new KingbaseInet("192.168.1.5/24")));
            provider.Parameters.Add(new KingbaseParameter("c", new KingbaseInet("192.168.1.0/24")) { KingbaseDbType = KingbaseDbType.Cidr });
            provider.Parameters.Add(new KingbaseParameter("m", new KingbaseMacAddress("08:00:2b:01:02:03")));
            provider.Parameters.Add(new KingbaseParameter("n", new KingbaseMacAddress("08:00:2b:01:02:03:04:05")));
            await using var typed = await provider.ExecuteReaderAsync(token);
            Assert.True(await typed.ReadAsync(token));
            Assert.Equal(typeof(KingbaseInet), typed.GetProviderSpecificFieldType(0));
            Assert.Equal("192.168.1.5/24", Assert.IsType<KingbaseInet>(typed.GetProviderSpecificValue(0)).Text);
            Assert.Equal("192.168.1.0/24", typed.GetFieldValue<KingbaseInet>(1).Text);
            Assert.Equal("08:00:2b:01:02:03", Assert.IsType<KingbaseMacAddress>(typed.GetProviderSpecificValue(2)).Text);
            Assert.Equal("08:00:2b:01:02:03:04:05", typed.GetFieldValue<KingbaseMacAddress>(3).Text);
            Assert.Equal("192.168.1.5/24", typed.GetString(0));
            Assert.False(await typed.ReadAsync(token));
        });
}
