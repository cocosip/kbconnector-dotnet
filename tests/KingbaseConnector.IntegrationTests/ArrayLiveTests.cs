namespace KingbaseConnector.IntegrationTests;

/// <summary>E100 LIVE acceptance: arrays bind, round-trip and read back through their element codec.</summary>
public sealed class ArrayLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    // SQL Server mode rejects the PG array cast and constructor with 42601, so it cannot exercise array values.
    public Task ArraysRoundTripThroughParametersAndResults(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var command = new KingbaseCommand("SELECT @p::int4[]", connection))
            {
                command.Parameters.AddWithValue("p", new[] { 1, 2, 3 });
                Assert.Equal(new[] { 1, 2, 3 }, Assert.IsType<int[]>(await command.ExecuteScalarAsync(token)));
            }
            using (var text = new KingbaseCommand("SELECT ARRAY['a','b b']", connection))
                Assert.Equal(new[] { "a", "b b" }, Assert.IsType<string[]>(await text.ExecuteScalarAsync(token)));
            using (var empty = new KingbaseCommand("SELECT ARRAY[]::int4[]", connection))
                Assert.Empty(Assert.IsType<int[]>(await empty.ExecuteScalarAsync(token)));
        });
}
