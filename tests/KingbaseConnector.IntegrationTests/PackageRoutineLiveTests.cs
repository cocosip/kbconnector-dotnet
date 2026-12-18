using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>Q12 LIVE acceptance: Oracle-mode package functions and procedures through StoredProcedure commands.</summary>
public sealed class PackageRoutineLiveTests
{
    const string Schema = "kb_pkg_live";

    [LiveFact(writes: true)]
    public Task PackageFunctionMapsScalarOutput() => WithSchema(async (connection, token) =>
    {
        await Package(connection,
            "CREATE OR REPLACE PACKAGE kb_pkg_live.scalar_pkg AS FUNCTION twice(x INT) RETURN INT; END scalar_pkg;",
            "CREATE OR REPLACE PACKAGE BODY kb_pkg_live.scalar_pkg AS FUNCTION twice(x INT) RETURN INT IS BEGIN RETURN x * 2; END twice; END scalar_pkg;",
            token);
        using var command = new KingbaseCommand("kb_pkg_live.scalar_pkg.twice", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddWithValue("x", 21);
        var doubled = new KingbaseParameter("twice", DbType.Int32) { Direction = ParameterDirection.Output };
        command.Parameters.Add(doubled);
        await command.ExecuteNonQueryAsync(token);
        Assert.Equal(42, doubled.Value);
    });

    [LiveFact(writes: true)]
    public Task OverloadedPackageFunctionsResolveByBoundArgumentType() => WithSchema(async (connection, token) =>
    {
        await Package(connection,
            "CREATE OR REPLACE PACKAGE kb_pkg_live.ov_pkg AS FUNCTION twice(x INT) RETURN INT; FUNCTION twice(x TEXT) RETURN TEXT; END ov_pkg;",
            "CREATE OR REPLACE PACKAGE BODY kb_pkg_live.ov_pkg AS FUNCTION twice(x INT) RETURN INT IS BEGIN RETURN x * 2; END twice; FUNCTION twice(x TEXT) RETURN TEXT IS BEGIN RETURN x || ''!''; END twice; END ov_pkg;",
            token);
        using (var numeric = new KingbaseCommand("kb_pkg_live.ov_pkg.twice", connection) { CommandType = CommandType.StoredProcedure })
        {
            numeric.Parameters.AddWithValue("x", 21);
            var doubled = new KingbaseParameter("twice", DbType.Int32) { Direction = ParameterDirection.Output };
            numeric.Parameters.Add(doubled);
            await numeric.ExecuteNonQueryAsync(token);
            Assert.Equal(42, doubled.Value);
        }
        using (var text = new KingbaseCommand("kb_pkg_live.ov_pkg.twice", connection) { CommandType = CommandType.StoredProcedure })
        {
            text.Parameters.AddWithValue("x", "abc");
            var echoed = new KingbaseParameter("twice", DbType.String) { Direction = ParameterDirection.Output };
            text.Parameters.Add(echoed);
            await text.ExecuteNonQueryAsync(token);
            Assert.Equal("abc!", echoed.Value);
        }
    });

    [LiveFact(writes: true)]
    public Task DerivedParametersSelectTheMatchingPackageOverloadAndCallIt() => WithSchema(async (connection, token) =>
    {
        await Package(connection,
            "CREATE OR REPLACE PACKAGE kb_pkg_live.derive_pkg AS FUNCTION twice(x INT) RETURN INT; FUNCTION twice(x TEXT) RETURN TEXT; END derive_pkg;",
            "CREATE OR REPLACE PACKAGE BODY kb_pkg_live.derive_pkg AS FUNCTION twice(x INT) RETURN INT IS BEGIN RETURN x * 2; END twice; FUNCTION twice(x TEXT) RETURN TEXT IS BEGIN RETURN x || ''!''; END twice; END derive_pkg;",
            token);
        using (var ambiguous = new KingbaseCommand("kb_pkg_live.derive_pkg.twice", connection))
        {
            Assert.Throws<NotSupportedException>(() => KingbaseCommandBuilder.DeriveParameters(ambiguous));
            Assert.Empty(ambiguous.Parameters.Cast<KingbaseParameter>());
        }
        using (var numeric = new KingbaseCommand("kb_pkg_live.derive_pkg.twice", connection))
        {
            KingbaseCommandBuilder.DeriveParameters(numeric, "integer");
            Assert.Equal(CommandType.StoredProcedure, numeric.CommandType);
            var parameter = Assert.IsType<KingbaseParameter>(Assert.Single(numeric.Parameters.Cast<KingbaseParameter>()));
            Assert.Equal("x", parameter.ParameterName);
            Assert.Equal(ParameterDirection.Input, parameter.Direction);
            Assert.Equal("int4", parameter.DataTypeName);
            parameter.Value = 21;
            Assert.Equal(42, await numeric.ExecuteScalarAsync(token));
        }
        using (var text = new KingbaseCommand("kb_pkg_live.derive_pkg.twice", connection))
        {
            KingbaseCommandBuilder.DeriveParameters(text, "text");
            var parameter = Assert.IsType<KingbaseParameter>(Assert.Single(text.Parameters.Cast<KingbaseParameter>()));
            Assert.Equal("x", parameter.ParameterName);
            Assert.Equal(ParameterDirection.Input, parameter.Direction);
            Assert.Equal("text", parameter.DataTypeName);
            parameter.Value = "abc";
            Assert.Equal("abc!", await text.ExecuteScalarAsync(token));
        }
    });

    [LiveFact(writes: true)]
    public Task DerivedParametersUsePackageDeclarationDefaults() => WithSchema(async (connection, token) =>
    {
        await Package(connection,
            "CREATE OR REPLACE PACKAGE kb_pkg_live.default_pkg AS FUNCTION add(x INT DEFAULT 5, y INT DEFAULT 7) RETURN INT; END default_pkg;",
            "CREATE OR REPLACE PACKAGE BODY kb_pkg_live.default_pkg AS FUNCTION add(x INT DEFAULT 5, y INT DEFAULT 7) RETURN INT IS BEGIN RETURN x + y; END add; END default_pkg;",
            token);
        using var command = new KingbaseCommand("kb_pkg_live.default_pkg.add", connection);
        KingbaseCommandBuilder.DeriveParameters(command);
        Assert.Equal(2, command.Parameters.Count);
        Assert.All(command.Parameters.Cast<KingbaseParameter>(), parameter =>
        {
            Assert.Equal(ParameterDirection.Input, parameter.Direction);
            Assert.True(parameter.UseDefault);
        });
        Assert.Equal(12, await command.ExecuteScalarAsync(token));
        var x = (KingbaseParameter)command.Parameters[0];
        x.UseDefault = false;
        x.Value = 3;
        Assert.Equal(10, await command.ExecuteScalarAsync(token));
        await using (var transaction = await connection.BeginTransactionAsync(token))
        {
            using var inside = new KingbaseCommand("kb_pkg_live.default_pkg.add", connection) { Transaction = transaction };
            KingbaseCommandBuilder.DeriveParameters(inside);
            Assert.Equal(12, await inside.ExecuteScalarAsync(token));
            await transaction.CommitAsync(token);
        }
    });

    [LiveFact(writes: true)]
    public Task PackageFunctionAcceptsNullInputAndReturnsNullOutput() => WithSchema(async (connection, token) =>
    {
        await Package(connection,
            "CREATE OR REPLACE PACKAGE kb_pkg_live.null_pkg AS FUNCTION mirror(x TEXT) RETURN TEXT; FUNCTION nothing(x INT) RETURN TEXT; END null_pkg;",
            "CREATE OR REPLACE PACKAGE BODY kb_pkg_live.null_pkg AS FUNCTION mirror(x TEXT) RETURN TEXT IS BEGIN RETURN COALESCE(x, ''was-null''); END mirror; FUNCTION nothing(x INT) RETURN TEXT IS BEGIN RETURN NULL; END nothing; END null_pkg;",
            token);
        using (var command = new KingbaseCommand("kb_pkg_live.null_pkg.mirror", connection) { CommandType = CommandType.StoredProcedure })
        {
            command.Parameters.Add(new KingbaseParameter("x", DBNull.Value) { DataTypeName = "text", DbType = DbType.String });
            var mirrored = new KingbaseParameter("mirror", DbType.String) { Direction = ParameterDirection.Output };
            command.Parameters.Add(mirrored);
            await command.ExecuteNonQueryAsync(token);
            Assert.Equal("was-null", mirrored.Value);
        }
        using (var command = new KingbaseCommand("kb_pkg_live.null_pkg.nothing", connection) { CommandType = CommandType.StoredProcedure })
        {
            command.Parameters.AddWithValue("x", 1);
            var nothing = new KingbaseParameter("nothing", DbType.String) { Direction = ParameterDirection.Output };
            command.Parameters.Add(nothing);
            await command.ExecuteNonQueryAsync(token);
            Assert.Equal(DBNull.Value, nothing.Value);
        }
    });

    [LiveFact(writes: true)]
    public Task PackageProcedureRetriesAsCallAndRecordsItsInput() => WithSchema(async (connection, token) =>
    {
        await Execute(connection, "CREATE TABLE kb_pkg_live.proc_log (x INTEGER)", token);
        await Package(connection,
            "CREATE OR REPLACE PACKAGE kb_pkg_live.proc_pkg AS PROCEDURE record_it(x INT); END proc_pkg;",
            "CREATE OR REPLACE PACKAGE BODY kb_pkg_live.proc_pkg AS PROCEDURE record_it(x INT) IS BEGIN INSERT INTO kb_pkg_live.proc_log VALUES (x); END record_it; END proc_pkg;",
            token);
        using var command = new KingbaseCommand("kb_pkg_live.proc_pkg.record_it", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddWithValue("x", 7);
        await command.ExecuteNonQueryAsync(token);
        using var check = new KingbaseCommand("SELECT x FROM kb_pkg_live.proc_log", connection);
        Assert.Equal(7, await check.ExecuteScalarAsync(token));
    });

    static async Task WithSchema(Func<KingbaseConnection, CancellationToken, Task> action) =>
        await LiveProfile.Run(KingbaseCompatibilityMode.Oracle, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            await Execute(connection, "DROP SCHEMA IF EXISTS " + Schema + " CASCADE", token);
            await Execute(connection, "CREATE SCHEMA " + Schema, token);
            try { await action(connection, token); }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await Execute(connection, "DROP SCHEMA IF EXISTS " + Schema + " CASCADE", cleanup.Token);
            }
        });

    static async Task Package(KingbaseConnection connection, string specification, string body, CancellationToken token)
    {
        await Execute(connection, "DO $$ BEGIN EXECUTE '" + specification + "'; END $$;", token);
        await Execute(connection, "DO $$ BEGIN EXECUTE '" + body + "'; END $$;", token);
    }

    static async Task Execute(KingbaseConnection connection, string sql, CancellationToken token)
    {
        using var command = new KingbaseCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}
