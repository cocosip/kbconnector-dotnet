using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>Q14 LIVE acceptance: SQL Server-mode T-SQL procedures return result sets through CALL.</summary>
public sealed class SqlServerRoutineLiveTests
{
    const string Schema = "kb_tsql_live";

    [LiveFact(writes: true)]
    public Task TsqlProcedureResultSetWorksThroughCallAndStoredProcedure() => WithSchema(async (connection, token) =>
    {
        await Execute(connection,
            "CREATE PROCEDURE kb_tsql_live.twice (x INT) AS BEGIN SELECT x * 2 AS doubled END", token);

        using (var text = new KingbaseCommand("CALL kb_tsql_live.twice(@x)", connection))
        {
            text.Parameters.AddWithValue("x", 21);
            using var reader = await text.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("doubled", reader.GetName(0));
            Assert.Equal(42, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(token));
            Assert.False(await reader.NextResultAsync(token));
        }

        using var streaming = new KingbaseCommand("CALL kb_tsql_live.twice(@x)", connection);
        streaming.Parameters.AddWithValue("x", 21);
        using (var reader = await streaming.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(42, await reader.GetFieldValueAsync<int>(0, token));
            Assert.False(await reader.ReadAsync(token));
        }

        using var procedure = new KingbaseCommand("kb_tsql_live.twice", connection) { CommandType = CommandType.StoredProcedure };
        procedure.Parameters.AddWithValue("x", 21);
        using (var reader = await procedure.ExecuteReaderAsync(token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("doubled", reader.GetName(0));
            Assert.Equal(42, reader.GetInt32(0));
            Assert.False(await reader.ReadAsync(token));
        }
    });

    [LiveFact(writes: true)]
    public Task TsqlProcedureSideEffectWorksThroughStoredProcedureCall() => WithSchema(async (connection, token) =>
    {
        await Execute(connection, "CREATE TABLE kb_tsql_live.proc_log (x INTEGER)", token);
        await Execute(connection,
            "CREATE PROCEDURE kb_tsql_live.record_it (x INT) AS BEGIN INSERT INTO kb_tsql_live.proc_log VALUES (x) END", token);
        using var procedure = new KingbaseCommand("kb_tsql_live.record_it", connection) { CommandType = CommandType.StoredProcedure };
        procedure.Parameters.AddWithValue("x", 7);
        await procedure.ExecuteNonQueryAsync(token);
        using var check = new KingbaseCommand("SELECT x FROM kb_tsql_live.proc_log", connection);
        Assert.Equal(7, await check.ExecuteScalarAsync(token));
    });

    static async Task WithSchema(Func<KingbaseConnection, CancellationToken, Task> action) =>
        await LiveProfile.Run(KingbaseCompatibilityMode.SqlServer, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            await Execute(connection, "DROP SCHEMA IF EXISTS " + Schema + " CASCADE", token);
            await Execute(connection, "CREATE SCHEMA " + Schema, token);
            try { await action(connection, token); }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await Execute(connection, "DROP SCHEMA IF EXISTS " + Schema + " CASCADE", cleanup.Token);
            }
        });

    static async Task Execute(KingbaseConnection connection, string sql, CancellationToken token)
    {
        using var command = new KingbaseCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}
