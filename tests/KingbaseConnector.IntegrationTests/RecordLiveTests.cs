namespace KingbaseConnector.IntegrationTests;

/// <summary>E101 LIVE acceptance: an anonymous record reads as its field texts.</summary>
public sealed class RecordLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task RecordColumnsExposeFieldTexts(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var command = new KingbaseCommand("SELECT ROW(1, 'a b'::text, NULL::text)", connection);
            await using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(new[] { "1", "a b", null }, Assert.IsType<string[]>(reader.GetValue(0)));
        });
}
