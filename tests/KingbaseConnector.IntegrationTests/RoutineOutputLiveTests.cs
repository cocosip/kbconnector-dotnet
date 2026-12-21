using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>Q11 LIVE acceptance: routine outputs through streaming and batch commands.</summary>
public sealed class RoutineOutputLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task StreamingFunctionOutputMapsAcrossSupportedModes(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            await Execute(connection, mode == KingbaseCompatibilityMode.MySql
                ? "CREATE FUNCTION pg_temp.kbc_stream_out(value int, OUT doubled int) AS $$ BEGIN doubled := value * 2; END $$ LANGUAGE plpgsql"
                : "CREATE FUNCTION pg_temp.kbc_stream_out(value int, OUT doubled int) AS $$ SELECT $1 * 2 $$ LANGUAGE sql", token);
            using var command = new KingbaseCommand("pg_temp.kbc_stream_out", connection) { CommandType = CommandType.StoredProcedure };
            command.Parameters.AddWithValue("value", 21);
            var doubled = new KingbaseParameter("doubled", DbType.Int32) { Direction = ParameterDirection.Output };
            command.Parameters.Add(doubled);
            using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token))
            {
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(42, await reader.GetFieldValueAsync<int>(0, token));
                Assert.False(await reader.ReadAsync(token));
            }
            Assert.Equal(42, doubled.Value);
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task BatchFunctionOutputAndTableDirectMapInOrder(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            await Execute(connection, mode == KingbaseCompatibilityMode.MySql
                ? "CREATE FUNCTION pg_temp.kbc_batch_double(value int, OUT doubled int) AS $$ BEGIN doubled := value * 2; END $$ LANGUAGE plpgsql"
                : "CREATE FUNCTION pg_temp.kbc_batch_double(value int, OUT doubled int) AS $$ SELECT $1 * 2 $$ LANGUAGE sql", token);
            await Execute(connection, "CREATE TEMP TABLE kb_batch_items (id integer)", token);
            await Execute(connection, "INSERT INTO kb_batch_items (id) VALUES (1)", token);
            await Execute(connection, "INSERT INTO kb_batch_items (id) VALUES (2)", token);
            using var batch = connection.CreateBatch();
            var routine = batch.CreateBatchCommand();
            routine.CommandText = "pg_temp.kbc_batch_double";
            routine.CommandType = CommandType.StoredProcedure;
            routine.Parameters.AddWithValue("value", 21);
            var doubled = new KingbaseParameter("doubled", DbType.Int32) { Direction = ParameterDirection.Output };
            routine.Parameters.Add(doubled);
            batch.BatchCommands.Add(routine);
            var table = batch.CreateBatchCommand();
            table.CommandText = "kb_batch_items";
            table.CommandType = CommandType.TableDirect;
            batch.BatchCommands.Add(table);

            var ids = new List<int>();
            using (var reader = await batch.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token))
            {
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(42, await reader.GetFieldValueAsync<int>(0, token));
                Assert.False(await reader.ReadAsync(token));
                Assert.True(await reader.NextResultAsync(token));
                while (await reader.ReadAsync(token)) ids.Add(await reader.GetFieldValueAsync<int>(0, token));
                Assert.False(await reader.NextResultAsync(token));
            }
            Assert.Equal(new[] { 1, 2 }, ids.OrderBy(id => id));
            Assert.Equal(42, doubled.Value);
            Assert.Equal(KingbaseBatchCommandStatus.Succeeded, routine.ExecutionStatus);
            Assert.Equal(KingbaseBatchCommandStatus.Succeeded, table.ExecutionStatus);
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task BatchTableDirectWorksInFourModes(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            await Execute(connection, "CREATE TEMP TABLE kb_batch_table (id integer)", token);
            await Execute(connection, "INSERT INTO kb_batch_table (id) VALUES (5)", token);
            await Execute(connection, "INSERT INTO kb_batch_table (id) VALUES (6)", token);
            using var batch = connection.CreateBatch();
            for (var i = 0; i < 2; i++)
            {
                var command = batch.CreateBatchCommand();
                command.CommandText = "kb_batch_table";
                command.CommandType = CommandType.TableDirect;
                batch.BatchCommands.Add(command);
            }
            using var reader = await batch.ExecuteReaderAsync(token);
            for (var i = 0; i < 2; i++)
            {
                if (i == 1) Assert.True(await reader.NextResultAsync(token));
                var rows = 0;
                while (await reader.ReadAsync(token)) { rows++; Assert.Contains(reader.GetInt32(0), new[] { 5, 6 }); }
                Assert.Equal(2, rows);
            }
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    public Task StreamingProcedureRetryMapsInputOutput(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            await Execute(connection,
                "CREATE PROCEDURE pg_temp.kbc_stream_proc(INOUT x int) AS $$ BEGIN x := x * 2; END $$ LANGUAGE plpgsql", token);
            using var command = new KingbaseCommand("pg_temp.kbc_stream_proc", connection) { CommandType = CommandType.StoredProcedure };
            var value = new KingbaseParameter("x", 21) { Direction = ParameterDirection.InputOutput, DbType = DbType.Int32 };
            command.Parameters.Add(value);
            using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token))
            {
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(42, await reader.GetFieldValueAsync<int>(0, token));
                Assert.False(await reader.ReadAsync(token));
            }
            Assert.Equal(42, value.Value);
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    public Task BatchProcedureInputOutputRetriesAsCallAndMapsTheRow(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            await Execute(connection,
                "CREATE PROCEDURE pg_temp.kbc_batch_proc(INOUT x int) AS $$ BEGIN x := x * 2; END $$ LANGUAGE plpgsql", token);
            using var batch = connection.CreateBatch();
            var routine = batch.CreateBatchCommand();
            routine.CommandText = "pg_temp.kbc_batch_proc";
            routine.CommandType = CommandType.StoredProcedure;
            var value = new KingbaseParameter("x", 21) { Direction = ParameterDirection.InputOutput, DbType = DbType.Int32 };
            routine.Parameters.Add(value);
            batch.BatchCommands.Add(routine);
            await batch.ExecuteNonQueryAsync(token);
            Assert.Equal(42, value.Value);
            Assert.Equal(KingbaseBatchCommandStatus.Succeeded, routine.ExecutionStatus);
            Assert.Null(batch.FailedCommandIndex);
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    public Task StreamingBatchProcedureRetryRecordsItsInput(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            await Execute(connection, "CREATE TEMP TABLE kb_batch_proc_log (x integer)", token);
            await Execute(connection,
                "CREATE PROCEDURE pg_temp.kbc_batch_touch(IN x int) AS $$ BEGIN INSERT INTO kb_batch_proc_log VALUES (x); END $$ LANGUAGE plpgsql", token);
            using var batch = connection.CreateBatch();
            var routine = batch.CreateBatchCommand();
            routine.CommandText = "pg_temp.kbc_batch_touch";
            routine.CommandType = CommandType.StoredProcedure;
            routine.Parameters.AddWithValue("x", 7);
            batch.BatchCommands.Add(routine);
            using (var reader = await batch.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token))
            {
                Assert.False(await reader.ReadAsync(token));
                Assert.False(await reader.NextResultAsync(token));
            }
            Assert.Equal(KingbaseBatchCommandStatus.Succeeded, routine.ExecutionStatus);
            using var check = new KingbaseCommand("SELECT x FROM kb_batch_proc_log", connection);
            Assert.Equal(7, await check.ExecuteScalarAsync(token));
        });

    static async Task Execute(KingbaseConnection connection, string sql, CancellationToken token)
    {
        using var command = new KingbaseCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}
