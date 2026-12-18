namespace KingbaseConnector.IntegrationTests;

/// <summary>P05: Target Session Attributes uses real role queries across a host list.</summary>
public sealed class TargetSessionAttributesLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task PrimaryTargetSelectsALivePrimaryAcrossAHostList(KingbaseCompatibilityMode mode) =>
        Select(mode, KingbaseTargetSessionAttributes.Primary);

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task PreferStandbyFallsBackToThePrimaryAcrossAHostList(KingbaseCompatibilityMode mode) =>
        Select(mode, KingbaseTargetSessionAttributes.PreferStandby);

    static Task Select(KingbaseCompatibilityMode mode, KingbaseTargetSessionAttributes target) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            var builder = new KingbaseConnectionStringBuilder(settings.ConnectionString)
            {
                TargetSessionAttributes = target, Pooling = false
            };
            builder.Host = "127.0.0.1," + settings.Host;
            builder["Port"] = "1," + settings.Port;
            await using var connection = new KingbaseConnection(builder.ConnectionString);
            await connection.OpenAsync(token);
            await using var command = new KingbaseCommand("SELECT 1", connection);
            Assert.Equal(1, await command.ExecuteScalarAsync(token));
        });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ReadWriteTargetRevalidatesAfterSessionBecomesReadOnly(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            var builder = new KingbaseConnectionStringBuilder(settings.ConnectionString)
            {
                TargetSessionAttributes = KingbaseTargetSessionAttributes.ReadWrite, Pooling = false
            };
            await using var connection = new KingbaseConnection(builder.ConnectionString);
            await connection.OpenAsync(token);
            await using (var set = new KingbaseCommand("SET default_transaction_read_only = on", connection))
                await set.ExecuteNonQueryAsync(token);
            await using var next = new KingbaseCommand("SELECT 1", connection);
            await Assert.ThrowsAsync<IOException>(() => next.ExecuteScalarAsync(token));
            Assert.Equal(System.Data.ConnectionState.Broken, connection.State);
        });
}
