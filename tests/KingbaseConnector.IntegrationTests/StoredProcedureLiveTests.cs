using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E97 LIVE acceptance: a stored-procedure command calls a real function and maps its OUT columns.</summary>
public sealed class StoredProcedureLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task FunctionCallMapsOutputColumnsBackToParameters(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            // MySQL mode is not in the theory: the server rejects every PG-style routine definition tested here
            // (OUT parameters and plain definitions alike) with SQLSTATE 42P13, so it cannot host this contract.
            using (var create = new KingbaseCommand(
                "CREATE FUNCTION pg_temp.kbc_echo_more(value text, OUT echoed text, OUT size int) " +
                "AS $$ SELECT $1 || '!', length($1::text) $$ LANGUAGE sql", connection))
                await create.ExecuteNonQueryAsync(token);

            using var command = new KingbaseCommand("pg_temp.kbc_echo_more", connection) { CommandType = CommandType.StoredProcedure };
            command.Parameters.AddWithValue("value", "abc");
            var echoed = new KingbaseParameter { ParameterName = "echoed", Direction = ParameterDirection.Output, DbType = DbType.String };
            var size = new KingbaseParameter { ParameterName = "size", Direction = ParameterDirection.Output, DbType = DbType.Int32 };
            command.Parameters.Add(echoed);
            command.Parameters.Add(size);
            await command.ExecuteNonQueryAsync(token);
            Assert.Equal("abc!", echoed.Value);
            Assert.Equal(3, size.Value);

            // The server resolves the overload from the bound argument types, so an integer argument reaches the
            // second definition without any client-side catalog lookup.
            using (var overload = new KingbaseCommand(
                "CREATE FUNCTION pg_temp.kbc_echo_more(value int, OUT echoed text) " +
                "AS $$ SELECT ($1 * 2)::text $$ LANGUAGE sql", connection))
                await overload.ExecuteNonQueryAsync(token);
            using var second = new KingbaseCommand("pg_temp.kbc_echo_more", connection) { CommandType = CommandType.StoredProcedure };
            second.Parameters.AddWithValue("value", 21);
            var doubled = new KingbaseParameter { ParameterName = "echoed", Direction = ParameterDirection.Output, DbType = DbType.String };
            second.Parameters.Add(doubled);
            await second.ExecuteNonQueryAsync(token);
            Assert.Equal("42", doubled.Value);
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    public Task ProcedureCallMapsTheInputOutputParameter(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            // SQL Server mode is not in the theory: its CALL returns no INOUT row, so the mapping reports the
            // missing value instead of inventing one.
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE PROCEDURE pg_temp.kbc_proc(INOUT x int) AS $$ BEGIN x := x * 2; END $$ LANGUAGE plpgsql", connection))
                await create.ExecuteNonQueryAsync(token);
            using var command = new KingbaseCommand("pg_temp.kbc_proc", connection) { CommandType = CommandType.StoredProcedure };
            var value = new KingbaseParameter { ParameterName = "x", Direction = ParameterDirection.InputOutput, Value = 21, DbType = DbType.Int32 };
            command.Parameters.Add(value);
            await command.ExecuteNonQueryAsync(token);
            Assert.Equal(42, value.Value);
        });
}
