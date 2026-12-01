using System.Globalization;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E94 LIVE acceptance: a real server error keeps its SQLSTATE and reports a non-retryable class.</summary>
public sealed class ErrorContractLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task DuplicateKeyKeepsItsStateAndIsNotTransient(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var create = new KingbaseCommand("CREATE TEMP TABLE kbc_error_contract(id int PRIMARY KEY)", connection);
            await create.ExecuteNonQueryAsync(token);
            using var insert = new KingbaseCommand("INSERT INTO kbc_error_contract VALUES(1)", connection);
            await insert.ExecuteNonQueryAsync(token);
            var error = await Assert.ThrowsAsync<KingbaseException>(() => insert.ExecuteNonQueryAsync(token));
            Assert.Equal("23505", error.SqlState);
            Assert.False(error.IsTransient);
            Assert.DoesNotContain("kbc_error_contract", error.Message, StringComparison.Ordinal);
            Assert.Equal(1, Convert.ToInt32(await ScalarAsync(connection, "SELECT count(*) FROM kbc_error_contract", token), CultureInfo.InvariantCulture));
        });

    static async Task<object?> ScalarAsync(KingbaseConnection connection, string sql, CancellationToken token)
    {
        using var command = new KingbaseCommand(sql, connection);
        return await command.ExecuteScalarAsync(token);
    }
}
