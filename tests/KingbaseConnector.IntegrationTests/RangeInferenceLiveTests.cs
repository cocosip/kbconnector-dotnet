using KingbaseConnector;

namespace KingbaseConnector.IntegrationTests;

public sealed class RangeInferenceLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task RangeInferenceAndExplicitSelectorRoundTrip(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using var command = new KingbaseCommand("SELECT CAST(:r AS pg_catalog.int4range), CAST(:r2 AS pg_catalog.int4range)", connection);
        var inferred = new KingbaseRange("1", "5", true, false).WithTypedBounds(1, 5);
        command.Parameters.Add(new KingbaseParameter("r", inferred));
        command.Parameters.Add(new KingbaseParameter("r2", new KingbaseRange("2", "8", true, false))
        {
            KingbaseDbType = KingbaseDbType.Range,
            DataTypeName = "pg_catalog.int4range"
        });
        using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        var first = Assert.IsType<KingbaseRange>(reader.GetValue(0));
        Assert.Equal(inferred, first);
        Assert.Equal(1, first.LowerValue);
        Assert.Equal(5, first.UpperValue);
        Assert.Equal(new KingbaseRange("2", "8", true, false), reader.GetValue(1));
    });
}
