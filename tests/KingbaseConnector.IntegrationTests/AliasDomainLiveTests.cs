using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E117 LIVE: a mode-native alias domain reads and binds through its proven base scalar.</summary>
public sealed class AliasDomainLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    public Task OracleAliasDomainsReadAsTheirBaseScalars(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using (var command = new KingbaseCommand(
            "SELECT 42::sys.natural, 1.5::sys.simple_double, 'abc'::sys.dbms_id, '2024-05-06 07:08:09'::sys.ora_date", connection))
        using (var reader = await command.ExecuteReaderAsync(token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(42, reader.GetInt32(0));
            Assert.Equal(1.5, reader.GetDouble(1));
            Assert.Equal("abc", reader.GetString(2));
            Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 9), reader.GetDateTime(3));
            Assert.Equal(typeof(int), reader.GetFieldType(0));
            Assert.Equal(typeof(DateTime), reader.GetFieldType(3));
        }
        using (var command = new KingbaseCommand("SELECT :p", connection))
        {
            command.Parameters.Add(new KingbaseParameter("p", 7) { DataTypeName = "sys.simple_integer" });
            Assert.Equal(7, await command.ExecuteScalarAsync(token));
        }
    });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    public Task MySqlAliasDomainsReadAsTheirBaseScalars(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using (var command = new KingbaseCommand(
            "SELECT 5::sys.mediumint, 'x y'::sys.longtext, '{\"a\": 1}'::sys.json, pg_catalog.convert_to('AB', 'UTF8')::sys.longblob", connection))
        using (var reader = await command.ExecuteReaderAsync(token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(5, reader.GetInt32(0));
            Assert.Equal("x y", reader.GetString(1));
            Assert.Contains("\"a\": 1", reader.GetString(2), StringComparison.Ordinal);
            Assert.Equal(new byte[] { 0x41, 0x42 }, reader.GetFieldValue<byte[]>(3));
        }
        using (var command = new KingbaseCommand("SELECT :p", connection))
        {
            command.Parameters.Add(new KingbaseParameter("p", 9) { DataTypeName = "sys.mediumint" });
            Assert.Equal(9, await command.ExecuteScalarAsync(token));
        }
    });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task SqlServerSysnameReadsAsText(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using var command = new KingbaseCommand("SELECT 'kb'::sys.sysname", connection);
        using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        Assert.Equal("kb", reader.GetString(0));
        Assert.Equal(typeof(string), reader.GetFieldType(0));
    });
}
