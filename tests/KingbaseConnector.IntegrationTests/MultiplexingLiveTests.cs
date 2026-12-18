using System.Data;
using KingbaseConnector;

namespace KingbaseConnector.IntegrationTests;

public sealed class MultiplexingLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task DataSourceMultiplexesQueriesOverIndependentConnections(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        using var dataSource = new KingbaseDataSourceBuilder(settings.ConnectionString).Build();
        var commands = new List<KingbaseMultiplexedCommand>();
        for (var i = 0; i < 6; i++)
        {
            var command = new KingbaseMultiplexedCommand("SELECT CAST(:p AS pg_catalog.int4) AS v, CAST(:t AS pg_catalog.text) AS t");
            command.Parameters.Add(new KingbaseParameter("p", i));
            command.Parameters.Add(new KingbaseParameter("t", "value" + i));
            commands.Add(command);
        }
        var results = await dataSource.ExecuteMultiplexedAsync(commands, maxConcurrency: 3, token);
        Assert.Equal(6, results.Count);
        for (var i = 0; i < results.Count; i++)
        {
            Assert.Equal(i, results[i].Scalar);
            Assert.Equal(new[] { "v", "t" }, results[i].ColumnNames);
            Assert.Single(results[i].Rows);
            Assert.Equal("value" + i, results[i].Rows[0][1]);
        }
        using (var connection = dataSource.CreateConnection())
        {
            connection.Open();
            Assert.Equal(ConnectionState.Open, connection.State);
        }
    });
}
