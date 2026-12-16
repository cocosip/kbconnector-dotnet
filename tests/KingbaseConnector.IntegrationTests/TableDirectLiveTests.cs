using System.Data;
using KingbaseConnector;

namespace KingbaseConnector.IntegrationTests;

/// <summary>CommandType.TableDirect reads a quoted table name on the buffered and streaming paths.</summary>
public sealed class TableDirectLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task TableDirectReadsTheTableOnBufferedAndStreamingReaders(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await Execute(connection, "CREATE TEMP TABLE kb_direct_items (id integer, label varchar(20))", token);
        await Execute(connection, "INSERT INTO kb_direct_items (id, label) VALUES (1, 'first')", token);
        await Execute(connection, "INSERT INTO kb_direct_items (id, label) VALUES (2, NULL)", token);

        using (var buffered = new KingbaseCommand("kb_direct_items", connection) { CommandType = CommandType.TableDirect })
        using (var reader = await buffered.ExecuteReaderAsync(token))
        {
            Assert.Equal(2, reader.FieldCount);
            Assert.Equal("id", reader.GetName(0));
            Assert.Equal("label", reader.GetName(1));
            var rows = new List<(int, string?)>();
            while (await reader.ReadAsync(token)) rows.Add((reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
            Assert.Equal(new[] { (1, "first"), (2, (string?)null) }, rows.OrderBy(row => row.Item1));
        }

        using (var streaming = new KingbaseCommand("kb_direct_items", connection) { CommandType = CommandType.TableDirect })
        using (var reader = await streaming.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token))
        {
            Assert.Equal(2, reader.FieldCount);
            Assert.Equal("id", reader.GetName(0));
            Assert.Equal("label", reader.GetName(1));
            var rows = new List<(int, string?)>();
            while (await reader.ReadAsync(token)) rows.Add((await reader.GetFieldValueAsync<int>(0, token), await reader.IsDBNullAsync(1, token) ? null : await reader.GetFieldValueAsync<string>(1, token)));
            Assert.Equal(new[] { (1, "first"), (2, (string?)null) }, rows.OrderBy(row => row.Item1));
        }
    });

    static async Task Execute(KingbaseConnection connection, string sql, CancellationToken token)
    {
        using var command = new KingbaseCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}
