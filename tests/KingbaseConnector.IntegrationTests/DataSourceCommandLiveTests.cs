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

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task DirectDataSourceCommandsPrepareReuseAndUnprepare(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            var builder = new KingbaseDataSourceBuilder(settings.ConnectionString);
            builder.ConnectionStringBuilder.Pooling = true;
            using var source = builder.Build();
            using var command = source.CreateCommand("SELECT :p");
            Assert.Equal(ConnectionState.Closed, command.Connection!.State);
            command.Parameters.AddWithValue("p", 11);
            await command.PrepareAsync(token);
            Assert.Equal(ConnectionState.Open, command.Connection.State);
            Assert.Equal(11, await command.ExecuteScalarAsync(token));
            command.Parameters[0].Value = 12;
            Assert.Equal(12, await command.ExecuteScalarAsync(token));
            await command.UnprepareAsync(token);
            Assert.Equal(12, await command.ExecuteScalarAsync(token));
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task DirectDataSourceCommandsParticipateInExplicitTransactions(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            var builder = new KingbaseDataSourceBuilder(settings.ConnectionString);
            builder.ConnectionStringBuilder.Pooling = true;
            using var source = builder.Build();
            using var command = source.CreateCommand("CREATE TEMPORARY TABLE kb_ds_direct_tx(id int)");
            await command.ExecuteNonQueryAsync(token);
            var connection = command.Connection!;
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                command.CommandText = "INSERT INTO kb_ds_direct_tx VALUES(:id)";
                command.Parameters.AddWithValue("id", 7);
                command.Transaction = transaction;
                Assert.Same(transaction, command.Transaction);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
                command.Transaction = null;
                await transaction.RollbackAsync(token);
            }
            command.Parameters.Clear();
            command.CommandText = "SELECT count(*) FROM kb_ds_direct_tx";
            Assert.Equal(0L, Convert.ToInt64(await command.ExecuteScalarAsync(token), System.Globalization.CultureInfo.InvariantCulture));
        });
}
