using System.Data;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>Q12: package routine DeriveParameters reads package subprogram declarations.</summary>
public sealed class PackageDeriveParametersTests
{
    static byte[] Result(params string?[][] rows)
    {
        var pieces = new List<byte[]> { Frame('1'), Frame('2'), Description(8, 9004) };
        pieces.AddRange(rows.Select(row => Row(row)));
        pieces.Add(Complete());
        pieces.Add(Ready());
        return Join(pieces.ToArray());
    }

    static byte[] DetailResult(params string?[][] rows)
    {
        var pieces = new List<byte[]> { Frame('1'), Frame('2'), Description(9, 9004) };
        pieces.AddRange(rows.Select(row => Row(row)));
        pieces.Add(Complete());
        pieces.Add(Ready());
        return Join(pieces.ToArray());
    }

    static byte[] ProbeResult(bool legacy) => Join(Frame('1'), Frame('2'), Description(1, 9004), Row([legacy ? "true" : "false"]), Complete(), Ready());

    static async Task ReadPackageProbe(Stream stream, CancellationToken token, bool legacy)
    {
        var frames = await ReadExtended(stream, token);
        var sql = Encoding.UTF8.GetString(frames[0]);
        Assert.Contains("pg_catalog.pg_proc", sql, StringComparison.Ordinal);
        Assert.Contains("sys_get_package_function_detail", sql, StringComparison.Ordinal);
        await stream.WriteAsync(ProbeResult(legacy), token);
    }

    static async Task ReadPackageLookup(Stream stream, CancellationToken token)
    {
        await ReadPackageProbe(stream, token, legacy: true);
        var frames = await ReadExtended(stream, token);
        var sql = Encoding.UTF8.GetString(frames[0]);
        Assert.Contains("sys_catalog.sys_get_package_function_detail", sql, StringComparison.Ordinal);
        Assert.Contains("pr.proargnames", sql, StringComparison.Ordinal);
        Assert.Contains("pg_get_function_arg_default", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackageDeclarationMapsDirectionsTypesAndTableColumns()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await ReadPackageLookup(stream, guard.Token);
            await stream.WriteAsync(Result(
                ["201", "bump", "f", "1", "x", "INOUT", "int4", null],
                ["201", "bump", "f", "2", "result", "OUT", "text", null],
                ["201", "bump", "f", "3", "ignored", "TABLE", "int4", null]), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("kb_schema.kb_pkg.bump", connection);
        KingbaseCommandBuilder.DeriveParameters(command);
        Assert.Equal(CommandType.StoredProcedure, command.CommandType);
        Assert.Equal(new[] { "x", "result" }, command.Parameters.Cast<KingbaseParameter>().Select(parameter => parameter.ParameterName));
        Assert.Equal(new[] { ParameterDirection.InputOutput, ParameterDirection.Output },
            command.Parameters.Cast<KingbaseParameter>().Select(parameter => parameter.Direction));
        Assert.Equal(new[] { "int4", "text" },
            command.Parameters.Cast<KingbaseParameter>().Select(parameter => parameter.DataTypeName));
        command.Dispose(); connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task PackageOverloadsRequireExplicitMatchingArgumentTypes()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            for (var query = 0; query < 5; query++)
            {
                await ReadPackageLookup(stream, guard.Token);
                await stream.WriteAsync(Result(
                    ["101", "twice", "f", "1", "x", "IN", "int4", null],
                    ["102", "twice", "f", "1", "x", "IN", "text", null]), guard.Token);
            }
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using (var ambiguous = new KingbaseCommand("kb_schema.kb_pkg.twice", connection))
        {
            Assert.Throws<NotSupportedException>(() => KingbaseCommandBuilder.DeriveParameters(ambiguous));
            Assert.Empty(ambiguous.Parameters.Cast<KingbaseParameter>());
        }
        using (var numeric = new KingbaseCommand("kb_schema.kb_pkg.twice", connection))
        {
            KingbaseCommandBuilder.DeriveParameters(numeric, "integer");
            var parameter = Assert.IsType<KingbaseParameter>(Assert.Single(numeric.Parameters.Cast<KingbaseParameter>()));
            Assert.Equal("x", parameter.ParameterName);
            Assert.Equal(ParameterDirection.Input, parameter.Direction);
            Assert.Equal("int4", parameter.DataTypeName);
        }
        using (var text = new KingbaseCommand("kb_schema.kb_pkg.twice", connection))
        {
            KingbaseCommandBuilder.DeriveParameters(text, "text");
            Assert.Equal("text", Assert.IsType<KingbaseParameter>(Assert.Single(text.Parameters.Cast<KingbaseParameter>())).DataTypeName);
        }
        using (var unmatched = new KingbaseCommand("kb_schema.kb_pkg.twice", connection))
            Assert.Throws<InvalidOperationException>(() => KingbaseCommandBuilder.DeriveParameters(unmatched, "int8"));
        using (var named = new KingbaseCommand("kb_schema.kb_pkg.twice", connection))
        {
            KingbaseCommandBuilder.DeriveParameters(named, new Dictionary<string, string> { ["x"] = "text" });
            Assert.Equal("text", Assert.IsType<KingbaseParameter>(Assert.Single(named.Parameters.Cast<KingbaseParameter>())).DataTypeName);
        }
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task PackageLookupUsesPgCatalogDetailAndParsesDeclarationDefaults()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await ReadPackageProbe(stream, guard.Token, legacy: false);
            var frames = await ReadExtended(stream, guard.Token);
            var sql = Encoding.UTF8.GetString(frames[0]);
            Assert.Contains("pg_catalog.sys_get_package_function_detail", sql, StringComparison.Ordinal);
            Assert.Contains("d.prosrc", sql, StringComparison.Ordinal);
            await stream.WriteAsync(DetailResult(
                ["501", "f_def", "f", "1", "x", "IN", "int4", null, "FUNCTION f_def(x INT DEFAULT 5) RETURN INT;"]), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("kb_schema.kb_pkg.f_def", connection);
        KingbaseCommandBuilder.DeriveParameters(command);
        var parameter = Assert.IsType<KingbaseParameter>(Assert.Single(command.Parameters.Cast<KingbaseParameter>()));
        Assert.Equal("x", parameter.ParameterName);
        Assert.Equal(ParameterDirection.Input, parameter.Direction);
        Assert.Equal("int4", parameter.DataTypeName);
        Assert.True(parameter.UseDefault);
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task MissingPackageRoutineAndMalformedNamesFailWithoutParameters()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            await ReadPackageLookup(stream, guard.Token);
            await stream.WriteAsync(Result(), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using (var missing = new KingbaseCommand("kb_schema.kb_pkg.absent", connection))
        {
            Assert.Throws<InvalidOperationException>(() => KingbaseCommandBuilder.DeriveParameters(missing));
            Assert.Empty(missing.Parameters.Cast<KingbaseParameter>());
        }
        foreach (var name in new[] { "a.b.c.d", ".b.c", "a..c", "a.b.", "a.b. c" })
        {
            using var invalid = new KingbaseCommand(name, connection);
            Assert.Throws<InvalidOperationException>(() => KingbaseCommandBuilder.DeriveParameters(invalid));
            Assert.Empty(invalid.Parameters.Cast<KingbaseParameter>());
        }
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task PackageDefaultedArgumentsMatchPositionallyAndByName()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            for (var query = 0; query < 5; query++)
            {
                await ReadPackageLookup(stream, guard.Token);
                var fallback = query is 3 or 4 ? null : "'fallback'::text";
                await stream.WriteAsync(Result(
                    ["201", "defaults", "f", "1", "required", "IN", "int4", null],
                    ["201", "defaults", "f", "2", "optional", "IN", "text", fallback],
                    ["201", "defaults", "f", "3", "out", "OUT", "int4", null]), guard.Token);
            }
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using (var positional = new KingbaseCommand("kb_schema.kb_pkg.defaults", connection))
        {
            KingbaseCommandBuilder.DeriveParameters(positional, "integer");
            Assert.Equal(new[] { "required", "optional", "out" }, positional.Parameters.Cast<KingbaseParameter>().Select(parameter => parameter.ParameterName));
            Assert.Equal(new[] { ParameterDirection.Input, ParameterDirection.Input, ParameterDirection.Output },
                positional.Parameters.Cast<KingbaseParameter>().Select(parameter => parameter.Direction));
            Assert.Equal(new[] { "int4", "text", "int4" },
                positional.Parameters.Cast<KingbaseParameter>().Select(parameter => parameter.DataTypeName));
        }
        using (var named = new KingbaseCommand("kb_schema.kb_pkg.defaults", connection))
        {
            KingbaseCommandBuilder.DeriveParameters(named, new Dictionary<string, string> { ["required"] = "int4" });
            Assert.Equal(3, named.Parameters.Count);
            Assert.Equal(ParameterDirection.Output, named.Parameters[2].Direction);
        }
        using (var missingRequired = new KingbaseCommand("kb_schema.kb_pkg.defaults", connection))
        {
            Assert.Throws<InvalidOperationException>(() =>
                KingbaseCommandBuilder.DeriveParameters(missingRequired, new Dictionary<string, string> { ["optional"] = "text" }));
            Assert.Empty(missingRequired.Parameters.Cast<KingbaseParameter>());
        }
        using (var hiddenDefault = new KingbaseCommand("kb_schema.kb_pkg.defaults", connection))
        {
            Assert.Throws<InvalidOperationException>(() =>
                KingbaseCommandBuilder.DeriveParameters(hiddenDefault, new Dictionary<string, string> { ["required"] = "int4" }));
            Assert.Empty(hiddenDefault.Parameters.Cast<KingbaseParameter>());
        }
        using (var explicitArguments = new KingbaseCommand("kb_schema.kb_pkg.defaults", connection))
        {
            KingbaseCommandBuilder.DeriveParameters(explicitArguments,
                new Dictionary<string, string> { ["required"] = "int4", ["optional"] = "text" });
            Assert.Equal(3, explicitArguments.Parameters.Count);
        }
        connection.Close(); await peer.WaitAsync(guard.Token);
    }
}
