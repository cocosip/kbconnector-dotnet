using KingbaseConnector;

namespace KingbaseConnector.IntegrationTests;

/// <summary>T30 LIVE acceptance: int2vector and oidvector read and bind through their space-separated text form.</summary>
public sealed class VectorCodecLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task VectorsRoundTripThroughReaderAndBoundParameters(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using (var command = new KingbaseCommand(
            "SELECT '1 -2 32767'::pg_catalog.int2vector AS iv, '0 4294967295'::pg_catalog.oidvector AS ov, ''::pg_catalog.int2vector AS empty", connection))
        using (var reader = await command.ExecuteReaderAsync(token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(typeof(short[]), reader.GetFieldType(0));
            Assert.Equal(typeof(uint[]), reader.GetFieldType(1));
            Assert.Equal(new short[] { 1, -2, 32767 }, Assert.IsType<short[]>(reader.GetValue(0)));
            Assert.Equal(new uint[] { 0, 4294967295 }, Assert.IsType<uint[]>(reader.GetValue(1)));
            // Oracle mode maps the empty string to NULL before the vector input function sees it.
            if (mode == KingbaseCompatibilityMode.Oracle) Assert.True(reader.IsDBNull(2));
            else Assert.Empty(Assert.IsType<short[]>(reader.GetValue(2)));
        }
        using (var bound = new KingbaseCommand("SELECT @iv AS iv, @ov AS ov", connection))
        {
            bound.Parameters.Add(new KingbaseParameter("iv", new short[] { 1, -2 }) { DataTypeName = "int2vector" });
            bound.Parameters.Add(new KingbaseParameter("ov", new uint[] { 0, 42 }) { DataTypeName = "oidvector" });
            using var reader = await bound.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(new short[] { 1, -2 }, Assert.IsType<short[]>(reader.GetValue(0)));
            Assert.Equal(new uint[] { 0, 42 }, Assert.IsType<uint[]>(reader.GetValue(1)));
        }
    });
}
