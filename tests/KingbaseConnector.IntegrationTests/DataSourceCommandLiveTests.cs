using System.Data;
using System.Data.Common;

namespace KingbaseConnector.IntegrationTests;

public sealed class DataSourceCommandLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task DirectDataSourceCommandsOpenAndReleaseOwnedPooledConnections(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            var builder = new KingbaseDataSourceBuilder(settings.ConnectionString);
            builder.ConnectionStringBuilder.Pooling = true;
            using var source = builder.Build();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var command = source.CreateCommand("SELECT :p");
                command.Parameters.AddWithValue("p", 42 + attempt);
                Assert.Equal(ConnectionState.Closed, command.Connection!.State);
                Assert.Equal(42 + attempt, await command.ExecuteScalarAsync(token));
                Assert.Equal(ConnectionState.Open, command.Connection.State);
            }
            DbDataSource bcl = source;
            using (DbCommand command = bcl.CreateCommand("SELECT 7"))
            {
                Assert.Equal(7, await command.ExecuteScalarAsync(token));
                Assert.Equal(ConnectionState.Open, command.Connection!.State);
            }
            using var afterDisposal = source.CreateCommand("SELECT 9");
            Assert.Equal(9, await afterDisposal.ExecuteScalarAsync(token));
        });
}
