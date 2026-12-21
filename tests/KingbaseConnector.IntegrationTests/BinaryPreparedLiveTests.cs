namespace KingbaseConnector.IntegrationTests;

public sealed class BinaryPreparedLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ExplicitlyPreparedBinaryResultsExecuteWithChangedValues(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var command = new KingbaseCommand("SELECT :p", connection) { BinaryResults = true };
            command.Parameters.AddWithValue("p", 42);
            await command.PrepareAsync(token);
            Assert.Equal(42, await command.ExecuteScalarAsync(token));
            command.Parameters[0].Value = 43;
            Assert.Equal(43, await command.ExecuteScalarAsync(token));
            await command.UnprepareAsync(token);
        });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task AutomaticallyPreparedBinaryResultsExecuteOnTheRealServer(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            var builder = new KingbaseConnectionStringBuilder(settings.ConnectionString)
            {
                MaxAutoPrepare = 1, AutoPrepareMinUsages = 1
            };
            using var connection = new KingbaseConnection(builder.ConnectionString);
            await connection.OpenAsync(token);
            using var command = new KingbaseCommand("SELECT :p", connection) { BinaryResults = true };
            command.Parameters.AddWithValue("p", 42);
            Assert.Equal(42, await command.ExecuteScalarAsync(token));
            command.Parameters[0].Value = 43;
            Assert.Equal(43, await command.ExecuteScalarAsync(token));
        });
}
