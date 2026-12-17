using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E98 LIVE acceptance: derived parameters drive a real routine call.</summary>
public sealed class DeriveParametersLiveTests
{
    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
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

            using var textOverload = new KingbaseCommand("pg_temp.kbc_derive", connection);
            KingbaseCommandBuilder.DeriveParameters(textOverload, "text");
            Assert.Equal(CommandType.StoredProcedure, textOverload.CommandType);
            Assert.Equal(3, textOverload.Parameters.Count);
            Assert.Equal(ParameterDirection.Input, textOverload.Parameters[0].Direction);
            Assert.Equal("text", Assert.IsType<KingbaseParameter>(textOverload.Parameters[0]).DataTypeName);
            textOverload.Parameters[0].Value = "ok";
            await textOverload.ExecuteNonQueryAsync(token);
            Assert.Equal("ok?", textOverload.Parameters[1].Value);
            Assert.Equal(2, textOverload.Parameters[2].Value);

            using var intOverload = new KingbaseCommand("pg_temp.kbc_derive", connection);
            KingbaseCommandBuilder.DeriveParameters(intOverload, "integer");
            Assert.Single(intOverload.Parameters);
            Assert.Equal(ParameterDirection.Input, intOverload.Parameters[0].Direction);
            Assert.Equal("int4", Assert.IsType<KingbaseParameter>(intOverload.Parameters[0]).DataTypeName);
            intOverload.Parameters[0].Value = 5;
            Assert.Equal(5, await intOverload.ExecuteScalarAsync(token));

            using var namedOverload = new KingbaseCommand("pg_temp.kbc_derive", connection);
            KingbaseCommandBuilder.DeriveParameters(namedOverload, new Dictionary<string, string> { ["value"] = "text" });
            Assert.Equal(3, namedOverload.Parameters.Count);
            Assert.Equal("text", Assert.IsType<KingbaseParameter>(namedOverload.Parameters[0]).DataTypeName);
            namedOverload.Parameters[0].Value = "named";
            await namedOverload.ExecuteNonQueryAsync(token);
            Assert.Equal("named?", namedOverload.Parameters[1].Value);

            using var unmatched = new KingbaseCommand("pg_temp.kbc_derive", connection);
            Assert.Throws<InvalidOperationException>(() => KingbaseCommandBuilder.DeriveParameters(unmatched, "int8"));

            using var missing = new KingbaseCommand("pg_temp.kbc_absent_routine", connection);
            Assert.Throws<InvalidOperationException>(() => KingbaseCommandBuilder.DeriveParameters(missing));
        });

    [LiveFact(writes: true)]
    public Task MySqlRoutineCatalogDescribesAndCallsTheRoutine() => LiveProfile.Run(KingbaseCompatibilityMode.MySql, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        // The MySQL mode rejects OUT arguments on an SQL function, so the fixture is a PL/pgSQL routine; its body
        // avoids the || operator, which that mode evaluates as logical OR.
        using (var create = new KingbaseCommand(
            "CREATE FUNCTION pg_temp.kbc_mysql(value text, OUT echoed text, OUT size int) LANGUAGE plpgsql " +
            "AS $$ BEGIN echoed := value; size := length(value); END $$", connection))
            await create.ExecuteNonQueryAsync(token);

        using (var parameters = await connection.GetSchemaAsync("ProcedureParameters", [null, null, "kbc_mysql", null], token))
        {
            var rows = parameters.Rows.Cast<DataRow>().ToArray();
            Assert.Equal(new[] { "value", "echoed", "size" }, rows.Select(row => row["PARAMETER_NAME"] as string));
            Assert.Equal(new[] { "IN", "OUT", "OUT" }, rows.Select(row => (string)row["PARAMETER_MODE"]));
            Assert.Equal(new[] { "text", "text", "int4" }, rows.Select(row => (string)row["UDT_NAME"]));
        }

        using var command = new KingbaseCommand("pg_temp.kbc_mysql", connection);
        KingbaseCommandBuilder.DeriveParameters(command);
        Assert.Equal(3, command.Parameters.Count);
        Assert.Equal(ParameterDirection.Input, command.Parameters[0].Direction);
        Assert.Equal(ParameterDirection.Output, command.Parameters[1].Direction);
        command.Parameters[0].Value = "hi";
        await command.ExecuteNonQueryAsync(token);
        Assert.Equal("hi", command.Parameters[1].Value);
        Assert.Equal(2, command.Parameters[2].Value);
    });
}
