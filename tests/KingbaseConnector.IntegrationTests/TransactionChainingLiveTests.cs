namespace KingbaseConnector.IntegrationTests;

public sealed class TransactionChainingLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql, false)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql, true)]
    [InlineData(KingbaseCompatibilityMode.Oracle, false)]
    [InlineData(KingbaseCompatibilityMode.Oracle, true)]
    [InlineData(KingbaseCompatibilityMode.MySql, false)]
    [InlineData(KingbaseCompatibilityMode.MySql, true)]
    [InlineData(KingbaseCompatibilityMode.SqlServer, false)]
    [InlineData(KingbaseCompatibilityMode.SqlServer, true)]
    public Task ChainedCommitOrRollbackEndsTheManagedOwnerAndStartsANewServerTransaction(
        KingbaseCompatibilityMode mode, bool rollback) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            var transaction = await connection.BeginTransactionAsync(token);
            using (var chain = new KingbaseCommand(rollback ? "ROLLBACK AND CHAIN" : "COMMIT AND CHAIN", connection))
                await chain.ExecuteNonQueryAsync(token);
            Assert.Null(transaction.Connection);
            await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.CommitAsync(token));
            using (var inside = new KingbaseCommand("SELECT 42", connection))
                Assert.Equal(42, await inside.ExecuteScalarAsync(token));
            using (var finish = new KingbaseCommand("ROLLBACK", connection))
                await finish.ExecuteNonQueryAsync(token);
            using var next = await connection.BeginTransactionAsync(token);
            using (var verify = new KingbaseCommand("SELECT 43", connection) { Transaction = next })
                Assert.Equal(43, await verify.ExecuteScalarAsync(token));
            await next.RollbackAsync(token);
        });
}
