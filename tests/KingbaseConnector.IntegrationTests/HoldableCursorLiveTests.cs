using System.Data;
using KingbaseConnector;

namespace KingbaseConnector.IntegrationTests;

public sealed class HoldableCursorLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task HoldableCursorFetchesForwardAndBackwardAfterCommit(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE FUNCTION pg_temp.kbc_holdable_cursor(OUT c refcursor) AS $$ BEGIN " +
                "EXECUTE 'DECLARE kbc_holdable SCROLL CURSOR WITH HOLD FOR SELECT g FROM generate_series(1,5) g'; " +
                "c := 'kbc_holdable'; END $$ LANGUAGE plpgsql", connection))
                await create.ExecuteNonQueryAsync(token);
            using var transaction = connection.BeginTransaction();
            using var call = new KingbaseCommand("pg_temp.kbc_holdable_cursor", connection)
            {
                CommandType = CommandType.StoredProcedure, Transaction = transaction
            };
            var output = new KingbaseParameter("c", null) { Direction = ParameterDirection.Output, DataTypeName = "refcursor" };
            call.Parameters.Add(output);
            using (var parent = await call.ExecuteReaderAsync(token))
            {
                Assert.True(await parent.ReadAsync(token));
                Assert.IsType<KingbaseCursor>(output.Value);
            }
            var cursor = Assert.IsType<KingbaseCursor>(output.Value);
            Assert.True(cursor.IsHoldableValid);
            await transaction.CommitAsync(token);
            Assert.True(cursor.IsHoldableValid);
            using (var rows = await cursor.FetchHoldableAsync(0, token))
            {
                var values = new List<int>();
                while (await rows.ReadAsync(token)) values.Add(rows.GetInt32(0));
                Assert.Equal(new[] { 1, 2, 3, 4, 5 }, values);
            }
            using (var rows = await cursor.FetchHoldableBackwardAsync(2, token))
            {
                var values = new List<int>();
                while (await rows.ReadAsync(token)) values.Add(rows.GetInt32(0));
                Assert.Equal(new[] { 5, 4 }, values);
            }
            await cursor.CloseHoldableAsync(token);
            Assert.False(cursor.IsHoldableValid);
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task NonHoldableCursorReturnsServerErrorAfterCommitAndKeepsConnectionUsable(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE FUNCTION pg_temp.kbc_nonholdable_cursor(OUT c refcursor) AS $$ BEGIN OPEN c FOR SELECT 42 AS x; END $$ LANGUAGE plpgsql",
                connection))
                await create.ExecuteNonQueryAsync(token);
            using var transaction = connection.BeginTransaction();
            using var call = new KingbaseCommand("pg_temp.kbc_nonholdable_cursor", connection)
            {
                CommandType = CommandType.StoredProcedure, Transaction = transaction
            };
            var output = new KingbaseParameter("c", null) { Direction = ParameterDirection.Output, DataTypeName = "refcursor" };
            call.Parameters.Add(output);
            using (var parent = await call.ExecuteReaderAsync(token))
            {
                Assert.True(await parent.ReadAsync(token));
                Assert.IsType<KingbaseCursor>(output.Value);
            }
            var cursor = Assert.IsType<KingbaseCursor>(output.Value);
            await transaction.CommitAsync(token);
            var error = await Assert.ThrowsAsync<KingbaseException>(async () =>
            {
                using var rows = await cursor.FetchHoldableAsync(0, token);
                await rows.ReadAsync(token);
            });
            Assert.Equal("34000", error.SqlState);
            using var check = new KingbaseCommand("SELECT 42", connection);
            Assert.Equal(42, await check.ExecuteScalarAsync(token));
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task HoldableCursorRollbackClosesCursorAndKeepsConnectionUsable(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE FUNCTION pg_temp.kbc_holdable_rollback(OUT c refcursor) AS $$ BEGIN " +
                "EXECUTE 'DECLARE kbc_holdable_rb SCROLL CURSOR WITH HOLD FOR SELECT g FROM generate_series(1,3) g'; " +
                "c := 'kbc_holdable_rb'; END $$ LANGUAGE plpgsql", connection))
                await create.ExecuteNonQueryAsync(token);
            using var transaction = connection.BeginTransaction();
            using var call = new KingbaseCommand("pg_temp.kbc_holdable_rollback", connection)
            {
                CommandType = CommandType.StoredProcedure, Transaction = transaction
            };
            var output = new KingbaseParameter("c", null) { Direction = ParameterDirection.Output, DataTypeName = "refcursor" };
            call.Parameters.Add(output);
            using (var parent = await call.ExecuteReaderAsync(token))
            {
                Assert.True(await parent.ReadAsync(token));
                Assert.IsType<KingbaseCursor>(output.Value);
            }
            var cursor = Assert.IsType<KingbaseCursor>(output.Value);
            await transaction.RollbackAsync(token);
            Assert.False(cursor.IsValid);
            var error = await Assert.ThrowsAsync<KingbaseException>(async () =>
            {
                using var rows = await cursor.FetchHoldableAsync(0, token);
                await rows.ReadAsync(token);
            });
            Assert.Equal("34000", error.SqlState);
            using var check = new KingbaseCommand("SELECT 42", connection);
            Assert.Equal(42, await check.ExecuteScalarAsync(token));
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task NonHoldableCursorOutsideTransactionReturnsServerErrorAndKeepsConnectionUsable(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE FUNCTION pg_temp.kbc_cursor_autocommit(OUT c refcursor) AS $$ BEGIN OPEN c FOR SELECT 42 AS x; END $$ LANGUAGE plpgsql",
                connection))
                await create.ExecuteNonQueryAsync(token);
            using var call = new KingbaseCommand("pg_temp.kbc_cursor_autocommit", connection)
            {
                CommandType = CommandType.StoredProcedure
            };
            var output = new KingbaseParameter("c", null) { Direction = ParameterDirection.Output, DataTypeName = "refcursor" };
            call.Parameters.Add(output);
            using (var parent = await call.ExecuteReaderAsync(token))
            {
                Assert.True(await parent.ReadAsync(token));
                Assert.IsType<KingbaseCursor>(output.Value);
            }
            var cursor = Assert.IsType<KingbaseCursor>(output.Value);
            var error = await Assert.ThrowsAsync<KingbaseException>(async () =>
            {
                using var rows = await cursor.FetchAsync(cancellationToken: token);
                await rows.ReadAsync(token);
            });
            Assert.Equal("34000", error.SqlState);
            using var check = new KingbaseCommand("SELECT 42", connection);
            Assert.Equal(42, await check.ExecuteScalarAsync(token));
        });
}
