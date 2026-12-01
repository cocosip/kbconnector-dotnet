using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E98 LIVE acceptance: derived parameters drive a real routine call.</summary>
public sealed class DeriveParametersLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    public Task DerivedParametersDescribeAndCallTheRoutine(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE FUNCTION pg_temp.kbc_derive(value text, OUT echoed text, OUT size int) " +
                "AS $$ SELECT $1 || '?', length($1::text) $$ LANGUAGE sql", connection))
                await create.ExecuteNonQueryAsync(token);

            using var command = new KingbaseCommand("pg_temp.kbc_derive", connection);
            KingbaseCommandBuilder.DeriveParameters(command);
            Assert.Equal(CommandType.StoredProcedure, command.CommandType);
            Assert.Equal(3, command.Parameters.Count);
            Assert.Equal(ParameterDirection.Input, command.Parameters[0].Direction);
            Assert.Equal("value", command.Parameters[0].ParameterName);
            Assert.Equal(ParameterDirection.Output, command.Parameters[1].Direction);
            Assert.Equal("echoed", command.Parameters[1].ParameterName);
            Assert.Equal("int4", Assert.IsType<KingbaseParameter>(command.Parameters[2]).DataTypeName);

            command.Parameters[0].Value = "hi";
            await command.ExecuteNonQueryAsync(token);
            Assert.Equal("hi?", command.Parameters[1].Value);
            Assert.Equal(2, command.Parameters[2].Value);

            using (var overload = new KingbaseCommand(
                "CREATE FUNCTION pg_temp.kbc_derive(value int) RETURNS int AS $$ SELECT $1 $$ LANGUAGE sql", connection))
                await overload.ExecuteNonQueryAsync(token);
            using var ambiguous = new KingbaseCommand("pg_temp.kbc_derive", connection);
            Assert.Throws<NotSupportedException>(() => KingbaseCommandBuilder.DeriveParameters(ambiguous));

            using var missing = new KingbaseCommand("pg_temp.kbc_absent_routine", connection);
            Assert.Throws<InvalidOperationException>(() => KingbaseCommandBuilder.DeriveParameters(missing));
        });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task RoutineCatalogMetadataGatedModesRejectDerivation(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            // These modes emulate a different information_schema shape, so their routine collections are gated
            // until mode-neutral sources land; derivation rejects instead of returning a wrong parameter list.
            await using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var command = new KingbaseCommand("kbc_absent_routine", connection);
            Assert.Throws<NotSupportedException>(() => KingbaseCommandBuilder.DeriveParameters(command));
            await Task.CompletedTask;
        });
}
