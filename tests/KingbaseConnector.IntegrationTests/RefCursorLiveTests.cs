using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E137: refcursor outputs become session/transaction-owned cursor resources.</summary>
public sealed class RefCursorLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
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
}
