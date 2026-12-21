using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E137: refcursor outputs become session/transaction-owned cursor resources.</summary>
public sealed class RefCursorLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task RefCursorOutputFetchesAfterTheParentReaderAndExpiresAtTransactionEnd(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE FUNCTION pg_temp.kbc_cursor(OUT c refcursor) AS $$ BEGIN OPEN c FOR SELECT 42 AS x; END $$ LANGUAGE plpgsql",
                connection))
                await create.ExecuteNonQueryAsync(token);
            using var transaction = connection.BeginTransaction();
            using var call = new KingbaseCommand("pg_temp.kbc_cursor", connection)
            {
                CommandType = CommandType.StoredProcedure, Transaction = transaction
            };
            var output = new KingbaseParameter("c", null) { Direction = ParameterDirection.Output, DataTypeName = "refcursor" };
            call.Parameters.Add(output);
            using (var parent = await call.ExecuteReaderAsync(token))
            {
                Assert.True(await parent.ReadAsync(token));
                var cursor = Assert.IsType<KingbaseCursor>(output.Value);
                Assert.True(cursor.IsValid);
                Assert.Throws<InvalidOperationException>(() => cursor.FetchAsync().GetAwaiter().GetResult());
            }
            var active = Assert.IsType<KingbaseCursor>(output.Value);
            using (var rows = await active.FetchAsync(cancellationToken: token))
            {
                Assert.True(await rows.ReadAsync(token));
                Assert.Equal(42, rows.GetInt32(0));
                Assert.False(await rows.ReadAsync(token));
            }
            await transaction.CommitAsync(token);
            Assert.False(active.IsValid);
            await Assert.ThrowsAsync<InvalidOperationException>(() => active.FetchAsync(cancellationToken: token));
            await active.CloseAsync(token);
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task CursorInputAndMultipleCursorOutputsStayInTheSameTransaction(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            foreach (var sql in new[]
            {
                "CREATE FUNCTION pg_temp.kbc_make_pair(OUT c1 refcursor, OUT c2 refcursor) AS $$ BEGIN OPEN c1 FOR SELECT 1 AS x; OPEN c2 FOR SELECT 2 AS x; END $$ LANGUAGE plpgsql",
                "CREATE FUNCTION pg_temp.kbc_read(c refcursor, OUT v int) AS $$ BEGIN FETCH c INTO v; END $$ LANGUAGE plpgsql"
            })
            {
                using var create = new KingbaseCommand(sql, connection);
                await create.ExecuteNonQueryAsync(token);
            }
            using var transaction = connection.BeginTransaction();
            using var make = new KingbaseCommand("pg_temp.kbc_make_pair", connection)
            {
                CommandType = CommandType.StoredProcedure, Transaction = transaction
            };
            var first = new KingbaseParameter("c1", null) { Direction = ParameterDirection.Output, DataTypeName = "refcursor" };
            var second = new KingbaseParameter("c2", null) { Direction = ParameterDirection.Output, DataTypeName = "refcursor" };
            make.Parameters.Add(first); make.Parameters.Add(second);
            await make.ExecuteNonQueryAsync(token);
            var cursor1 = Assert.IsType<KingbaseCursor>(first.Value);
            var cursor2 = Assert.IsType<KingbaseCursor>(second.Value);
            Assert.True(cursor1.IsValid && cursor2.IsValid);

            using var read = new KingbaseCommand("pg_temp.kbc_read", connection)
            {
                CommandType = CommandType.StoredProcedure, Transaction = transaction
            };
            read.Parameters.Add(new KingbaseParameter("c", cursor1));
            var output = new KingbaseParameter("v", null) { Direction = ParameterDirection.Output };
            read.Parameters.Add(output);
            await read.ExecuteNonQueryAsync(token);
            Assert.Equal(1, Convert.ToInt32(output.Value));

            using (var rows = await cursor2.FetchAsync(cancellationToken: token))
            {
                Assert.True(await rows.ReadAsync(token));
                Assert.Equal(2, rows.GetInt32(0));
                Assert.False(await rows.ReadAsync(token));
            }
            await cursor1.CloseAsync(token);
            await cursor2.CloseAsync(token);
            Assert.False(cursor1.IsValid);
            Assert.False(cursor2.IsValid);
            await transaction.CommitAsync(token);
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task StreamingCursorFetchReturnsRowsAndExpiresAtTransactionEnd(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE FUNCTION pg_temp.kbc_cursor_stream(OUT c refcursor) AS $$ BEGIN OPEN c FOR SELECT 7 AS x; END $$ LANGUAGE plpgsql",
                connection))
                await create.ExecuteNonQueryAsync(token);
            using var transaction = connection.BeginTransaction();
            using var call = new KingbaseCommand("pg_temp.kbc_cursor_stream", connection)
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
            Assert.True(cursor.IsValid);
            using (var rows = await cursor.FetchStreamingAsync(cancellationToken: token))
            {
                Assert.True(await rows.ReadAsync(token));
                Assert.Equal(7, rows.GetInt32(0));
                Assert.False(await rows.ReadAsync(token));
            }
            await transaction.CommitAsync(token);
            Assert.False(cursor.IsValid);
            await Assert.ThrowsAsync<InvalidOperationException>(() => cursor.FetchStreamingAsync(cancellationToken: token));
            await cursor.CloseAsync(token);
        });
}
