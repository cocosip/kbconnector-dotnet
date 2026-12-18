using System.Globalization;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E225 LIVE acceptance: parameterless multi-statement SQL blocks expose every result in all four modes.</summary>
public sealed class MultiStatementLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ParameterlessMultipleStatementsReturnEachResult(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var command = new KingbaseCommand("SELECT 1; SELECT 2", connection);
            using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(1, Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
            Assert.False(await reader.ReadAsync(token));
            Assert.True(await reader.NextResultAsync(token));
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(2, Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
            Assert.False(await reader.ReadAsync(token));
            Assert.False(await reader.NextResultAsync(token));
        });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ParameterizedMultipleStatementsBindEachStatement(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var command = new KingbaseCommand(
                "SELECT CAST(:a AS INT); SELECT CAST(:b AS INT) + CAST(:a AS INT)", connection);
            command.Parameters.AddWithValue("a", 7);
            command.Parameters.AddWithValue("b", 5);
            using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(7, Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
            Assert.True(await reader.NextResultAsync(token));
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(12, Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
            Assert.False(await reader.NextResultAsync(token));
        });
}
