using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>C19/A12 LIVE: direct ChangeDatabase reopens the target catalog while DataSource connections stay immutable.</summary>
public sealed class ConnectionLifecycleLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ChangeDatabaseReopensTargetCatalogAndDataSourceRejectsChange(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            var original = await Scalar(connection, "SELECT current_database()", token);
            var target = await Scalar(connection,
                "SELECT datname FROM pg_catalog.pg_database WHERE datallowconn AND datname <> current_database() " +
                "AND datname <> 'template1' ORDER BY datname LIMIT 1", token);
            Assert.False(string.IsNullOrWhiteSpace(original));
            Assert.False(string.IsNullOrWhiteSpace(target));
            var changes = 0;
            connection.StateChange += (_, _) => changes++;

            await connection.ChangeDatabaseAsync(target!, token);
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal(target, await Scalar(connection, "SELECT current_database()", token));

            using (var transaction = await connection.BeginTransactionAsync(token))
            {
                Assert.Throws<InvalidOperationException>(() => connection.ChangeDatabase(original!));
                await transaction.RollbackAsync(token);
            }
            connection.ChangeDatabase(original!);
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal(original, await Scalar(connection, "SELECT current_database()", token));
            Assert.True(changes >= 4);

            using var source = new KingbaseDataSourceBuilder(settings.ConnectionString).Build();
            await using var sourced = await source.OpenConnectionAsync(token);
            Assert.Throws<InvalidOperationException>(() => sourced.ChangeDatabase(target!));
            Assert.Equal(original, await Scalar(sourced, "SELECT current_database()", token));
        });

    static async Task<string?> Scalar(KingbaseConnection connection, string sql, CancellationToken token)
    {
        using var command = new KingbaseCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync(token), System.Globalization.CultureInfo.InvariantCulture);
    }
}
