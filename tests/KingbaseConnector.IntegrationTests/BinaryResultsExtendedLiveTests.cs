using System.Data;

namespace KingbaseConnector.IntegrationTests;

public sealed class BinaryResultsExtendedLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task MultiStatementPreparedAndTableDirectUseBinaryResults(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var command = new KingbaseCommand(
                "SELECT CAST(:v AS INT); SELECT CAST(:v AS INT) + 1", connection) { BinaryResults = true };
            command.Parameters.AddWithValue("v", 20);
            await command.PrepareAsync(token);
            for (var v = 20; v <= 21; v++)
            {
                command.Parameters[0].Value = v;
                foreach (var sequential in new[] { false, true })
                {
                    using var reader = await command.ExecuteReaderAsync(
                        sequential ? CommandBehavior.SequentialAccess : CommandBehavior.Default, token);
                    Assert.True(await reader.ReadAsync(token));
                    Assert.Equal(v, Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
                    Assert.False(await reader.ReadAsync(token));
                    Assert.True(await reader.NextResultAsync(token));
                    Assert.True(await reader.ReadAsync(token));
                    Assert.Equal(v + 1, Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
                    Assert.False(await reader.ReadAsync(token));
                    Assert.False(await reader.NextResultAsync(token));
                }
            }
            await command.UnprepareAsync(token);

            using (var parameterless = new KingbaseCommand(
                "SELECT CAST(1 AS INT); SELECT CAST(2 AS INT)", connection) { BinaryResults = true })
            using (var reader = await parameterless.ExecuteReaderAsync(token))
            {
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(1, Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
                Assert.True(await reader.NextResultAsync(token));
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(2, Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
                Assert.False(await reader.NextResultAsync(token));
            }

            using (var create = new KingbaseCommand(
                "CREATE TEMP TABLE kb_binary_direct_table (id integer, body text)", connection))
                await create.ExecuteNonQueryAsync(token);
            using (var insert = new KingbaseCommand(
                "INSERT INTO kb_binary_direct_table (id, body) VALUES (7, 'seven')", connection))
                await insert.ExecuteNonQueryAsync(token);
            foreach (var sequential in new[] { false, true })
            {
                using var direct = new KingbaseCommand("kb_binary_direct_table", connection)
                {
                    CommandType = CommandType.TableDirect, BinaryResults = true
                };
                using var reader = await direct.ExecuteReaderAsync(
                    sequential ? CommandBehavior.SequentialAccess : CommandBehavior.Default, token);
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(7, reader.GetInt32(0));
                Assert.Equal("seven", reader.GetString(1));
                Assert.False(await reader.ReadAsync(token));
            }
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task StoredProcedureOutputsAndStreamingRowsUseBinaryResults(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(mode == KingbaseCompatibilityMode.MySql
                ? "CREATE FUNCTION pg_temp.kbc_binary_out(value int, OUT doubled int) AS $$ BEGIN doubled := value * 2; END $$ LANGUAGE plpgsql"
                : "CREATE FUNCTION pg_temp.kbc_binary_out(value int, OUT doubled int) AS $$ SELECT $1 * 2 $$ LANGUAGE sql", connection))
                await create.ExecuteNonQueryAsync(token);

            using (var buffered = new KingbaseCommand("pg_temp.kbc_binary_out", connection)
            {
                CommandType = CommandType.StoredProcedure, BinaryResults = true
            })
            {
                buffered.Parameters.AddWithValue("value", 21);
                var output = new KingbaseParameter("doubled", DbType.Int32) { Direction = ParameterDirection.Output };
                buffered.Parameters.Add(output);
                await buffered.ExecuteNonQueryAsync(token);
                Assert.Equal(42, Convert.ToInt32(output.Value));
            }
            using (var streaming = new KingbaseCommand("pg_temp.kbc_binary_out", connection)
            {
                CommandType = CommandType.StoredProcedure, BinaryResults = true
            })
            {
                streaming.Parameters.AddWithValue("value", 5);
                var output = new KingbaseParameter("doubled", DbType.Int32) { Direction = ParameterDirection.Output };
                streaming.Parameters.Add(output);
                using var reader = await streaming.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(10, await reader.GetFieldValueAsync<int>(0, token));
                Assert.False(await reader.ReadAsync(token));
                Assert.Equal(10, Convert.ToInt32(output.Value));
            }
            using var check = new KingbaseCommand("SELECT 42", connection);
            Assert.Equal(42, await check.ExecuteScalarAsync(token));
        });
}
