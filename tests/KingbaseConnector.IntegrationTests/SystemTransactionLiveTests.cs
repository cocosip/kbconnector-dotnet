using System.Data;
using System.Transactions;
using KingbaseConnector;
using IsolationLevel = System.Transactions.IsolationLevel;

namespace KingbaseConnector.IntegrationTests;

/// <summary>X04 LIVE acceptance: a single-resource TransactionScope owns one local Kingbase transaction.</summary>
public sealed class SystemTransactionLiveTests
{
    static TransactionOptions ReadCommitted => new() { IsolationLevel = IsolationLevel.ReadCommitted };

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task OpenInsideScopeCommitsRollsBackAndWorksWithPooling(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, (settings, token) => WithTable(settings, mode, async (admin, table) =>
        {
            using (var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled))
            {
                using var connection = new KingbaseConnection(settings.ConnectionString);
                await connection.OpenAsync(token);
                await Execute(connection, $"INSERT INTO {table} (id) VALUES (1)", token);
                scope.Complete();
            }
            Assert.Equal(1L, await Count(admin, table, token));

            using (var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled))
            {
                using var connection = new KingbaseConnection(settings.ConnectionString);
                await connection.OpenAsync(token);
                await Execute(connection, $"INSERT INTO {table} (id) VALUES (2)", token);
            }
            Assert.Equal(1L, await Count(admin, table, token));

            var pooled = new KingbaseConnectionStringBuilder(settings.ConnectionString) { Pooling = true };
            using (var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled))
            {
                using var connection = new KingbaseConnection(pooled.ConnectionString);
                await connection.OpenAsync(token);
                await Execute(connection, $"INSERT INTO {table} (id) VALUES (3)", token);
                scope.Complete();
            }
            Assert.Equal(2L, await Count(admin, table, token));
        }));

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ExplicitEnlistTransactionAttachesAnOpenConnectionAndLeavesItUsable(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, (settings, token) => WithTable(settings, mode, async (admin, table) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled))
            {
                connection.EnlistTransaction(Transaction.Current);
                await Execute(connection, $"INSERT INTO {table} (id) VALUES (10)", token);
                scope.Complete();
            }
            Assert.Equal(1L, await Count(connection, table, token));

            using (var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled))
            {
                connection.EnlistTransaction(Transaction.Current);
                await Execute(connection, $"INSERT INTO {table} (id) VALUES (11)", token);
            }
            Assert.Equal(1L, await Count(connection, table, token));
            Assert.Equal(1L, await Count(admin, table, token));
        }));

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task TwoEnlistedConnectionsCommitInsideOneScope(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, (settings, token) => WithTable(settings, mode, async (admin, table) =>
        {
            using (var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled))
            {
                using (var first = new KingbaseConnection(settings.ConnectionString))
                {
                    await first.OpenAsync(token);
                    await Execute(first, $"INSERT INTO {table} (id) VALUES (20)", token);
                }
                using (var second = new KingbaseConnection(settings.ConnectionString))
                {
                    await second.OpenAsync(token);
                    await Execute(second, $"INSERT INTO {table} (id) VALUES (21)", token);
                }
                scope.Complete();
            }
            Assert.Equal(2L, await Count(admin, table, token));
        }));

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ReopeningInsideScopeReusesThePendingSessionWithOnePoolSlot(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, (settings, token) => WithTable(settings, mode, async (admin, table) =>
        {
            var pooled = new KingbaseConnectionStringBuilder(settings.ConnectionString) { Pooling = true, MaxPoolSize = 1 };
            var scope = new TransactionScope(TransactionScopeOption.Required, ReadCommitted, TransactionScopeAsyncFlowOption.Enabled);
            var disposed = false;
            try
            {
                using (var first = new KingbaseConnection(pooled.ConnectionString))
                {
                    await first.OpenAsync(token);
                    await Execute(first, $"INSERT INTO {table} (id) VALUES (30)", token);
                }
                using (var second = new KingbaseConnection(pooled.ConnectionString))
                {
                    await second.OpenAsync(token);
                    await Execute(second, $"INSERT INTO {table} (id) VALUES (31)", token);
                    scope.Complete();
                    scope.Dispose();
                    disposed = true;
                }
            }
            finally { if (!disposed) scope.Dispose(); }
            Assert.Equal(2L, await Count(admin, table, token));
        }));

    static async Task WithTable(KingbaseConnectionStringBuilder settings, KingbaseCompatibilityMode mode,
        Func<KingbaseConnection, string, Task> action)
    {
        var schema = "kb_scope_" + mode.ToString().ToLowerInvariant();
        var table = schema + ".rows";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        using var admin = new KingbaseConnection(settings.ConnectionString);
        await admin.OpenAsync(token);
        await Execute(admin, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", token);
        await Execute(admin, "CREATE SCHEMA " + schema, token);
        await Execute(admin, $"CREATE TABLE {table} (id INTEGER)", token);
        try { await action(admin, table); }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Execute(admin, "DROP SCHEMA IF EXISTS " + schema + " CASCADE", cleanup.Token);
        }
    }

    static async Task Execute(KingbaseConnection connection, string sql, CancellationToken token)
    {
        using var command = new KingbaseCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    static async Task<long> Count(KingbaseConnection connection, string table, CancellationToken token)
    {
        using var command = new KingbaseCommand($"SELECT count(*) FROM {table}", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token), System.Globalization.CultureInfo.InvariantCulture);
    }
}
