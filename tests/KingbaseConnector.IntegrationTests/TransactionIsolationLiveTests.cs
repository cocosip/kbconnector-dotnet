using System.Data;
using KingbaseConnector;

namespace KingbaseConnector.IntegrationTests;

/// <summary>Concurrent-transaction acceptance across the four PG-wire compatibility modes.</summary>
public sealed class TransactionIsolationLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task RepeatableReadKeepsItsSnapshotAndASubsequentTransactionSeesTheCommittedRow(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, (settings, token) => WithTable(settings, mode, async (first, second, table) =>
        {
            await Insert(first, table, 1, 10, token);
            using (var transaction = await first.BeginTransactionAsync(IsolationLevel.RepeatableRead, token))
            {
                Assert.Equal(1L, await Count(first, transaction, table, token));
                await Insert(second, table, 2, 20, token);
                Assert.Equal(1L, await Count(first, transaction, table, token));
                await transaction.CommitAsync(token);
            }
            Assert.Equal(2L, await Count(first, null, table, token));
        }));

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ReadCommittedSeesAConcurrentCommit(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, (settings, token) => WithTable(settings, mode, async (first, second, table) =>
        {
            await Insert(first, table, 1, 10, token);
            using (var transaction = await first.BeginTransactionAsync(IsolationLevel.ReadCommitted, token))
            {
                Assert.Equal(1L, await Count(first, transaction, table, token));
                await Insert(second, table, 2, 20, token);
                Assert.Equal(2L, await Count(first, transaction, table, token));
                await transaction.CommitAsync(token);
            }
        }));

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ReadOnlyTransactionRejectsWritesAndRollsBackCleanly(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, (settings, token) => WithTable(settings, mode, async (first, _, table) =>
        {
            using (var transaction = await first.BeginTransactionAsync(IsolationLevel.ReadCommitted, readOnly: true, token))
            {
                using var insert = new KingbaseCommand($"INSERT INTO {table} (id, v) VALUES (2, 20)", first) { Transaction = transaction };
                var error = await Assert.ThrowsAsync<KingbaseException>(() => insert.ExecuteNonQueryAsync(token));
                Assert.Equal("25006", error.SqlState);
                await transaction.RollbackAsync(token);
            }
            Assert.Equal(0L, await Count(first, null, table, token));
            await Insert(first, table, 3, 30, token);
            Assert.Equal(1L, await Count(first, null, table, token));
        }));

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task SerializableConflictIsTransientAndLeavesTheCommittedValue(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, (settings, token) => WithTable(settings, mode, async (first, second, table) =>
        {
            await Insert(first, table, 1, 10, token);
            using (var transaction = await first.BeginTransactionAsync(IsolationLevel.Serializable, token))
            {
                Assert.Equal(10L, await ScalarLong(first, transaction, $"SELECT v FROM {table} WHERE id = 1", token));
                using (var update = new KingbaseCommand($"UPDATE {table} SET v = 20 WHERE id = 1", second))
                    Assert.Equal(1, await update.ExecuteNonQueryAsync(token));
                using var conflict = new KingbaseCommand($"UPDATE {table} SET v = 30 WHERE id = 1", first) { Transaction = transaction };
                var error = await Assert.ThrowsAsync<KingbaseException>(() => conflict.ExecuteNonQueryAsync(token));
                Assert.Contains(error.SqlState, new[] { "40001", "40P01" });
                Assert.True(error.IsTransient);
                await transaction.RollbackAsync(token);
            }
            Assert.Equal(20L, await ScalarLong(first, null, $"SELECT v FROM {table} WHERE id = 1", token));
        }));

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task SavepointRollbackRevertsDdlAndRowsWrittenAfterIt(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, (settings, token) => WithTable(settings, mode, async (first, _, table) =>
        {
            var schema = table.Split('.')[0];
            await Insert(first, table, 1, 10, token);
            using (var transaction = await first.BeginTransactionAsync(IsolationLevel.ReadCommitted, token))
            {
                await transaction.SaveAsync("kb_iso_save", token);
                using (var ddl = new KingbaseCommand($"CREATE TABLE {schema}.after_save (id INTEGER)", first) { Transaction = transaction })
                    await ddl.ExecuteNonQueryAsync(token);
                using (var insert = new KingbaseCommand($"INSERT INTO {table} (id, v) VALUES (2, 20)", first) { Transaction = transaction })
                    Assert.Equal(1, await insert.ExecuteNonQueryAsync(token));
                await transaction.RollbackAsync("kb_iso_save", token);
                await transaction.CommitAsync(token);
            }
            Assert.Equal(1L, await Count(first, null, table, token));
            // The rolled-back CREATE TABLE left no relation behind, so creating it again succeeds.
            using (var again = new KingbaseCommand($"CREATE TABLE {schema}.after_save (id INTEGER)", first))
                await again.ExecuteNonQueryAsync(token);
        }));

    static async Task WithTable(KingbaseConnectionStringBuilder settings, KingbaseCompatibilityMode mode,
        Func<KingbaseConnection, KingbaseConnection, string, Task> action)
    {
        var schema = "kb_iso_" + mode.ToString().ToLowerInvariant();
        var table = schema + ".sample";
        using var token = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var cancellation = token.Token;
        using var first = new KingbaseConnection(settings.ConnectionString);
        using var second = new KingbaseConnection(settings.ConnectionString);
        await first.OpenAsync(cancellation);
        await second.OpenAsync(cancellation);
        await Execute(first, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", cancellation);
        await Execute(first, "CREATE SCHEMA " + schema, cancellation);
        await Execute(first, $"CREATE TABLE {table} (id INTEGER, v INTEGER)", cancellation);
        try { await action(first, second, table); }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Execute(first, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", cleanup.Token);
        }
    }

    static async Task Execute(KingbaseConnection connection, string sql, CancellationToken token)
    {
        using var command = new KingbaseCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    static async Task Insert(KingbaseConnection connection, string table, int id, int value, CancellationToken token)
    {
        using var command = new KingbaseCommand($"INSERT INTO {table} (id, v) VALUES ({id}, {value})", connection);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
    }

    static async Task<long> Count(KingbaseConnection connection, KingbaseTransaction? transaction, string table, CancellationToken token) =>
        await ScalarLong(connection, transaction, $"SELECT count(*) FROM {table}", token);

    static async Task<long> ScalarLong(KingbaseConnection connection, KingbaseTransaction? transaction, string sql, CancellationToken token)
    {
        using var command = new KingbaseCommand(sql, connection) { Transaction = transaction };
        return Convert.ToInt64(await command.ExecuteScalarAsync(token), System.Globalization.CultureInfo.InvariantCulture);
    }
}
