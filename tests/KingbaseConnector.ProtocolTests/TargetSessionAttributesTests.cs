using System.Globalization;
using System.Data;
using System.Net;
using System.Net.Sockets;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>P05: role queries select or reject endpoints according to Target Session Attributes.</summary>
public sealed class TargetSessionAttributesTests
{
    const string Product = "KingbaseES V009R001C001B0001";

    static KingbaseConnectionStringBuilder Settings(KingbaseTargetSessionAttributes target, params int[] ports)
    {
        var builder = new KingbaseConnectionStringBuilder
        {
            Host = string.Join(",", ports.Select(_ => "127.0.0.1")), Database = "db", Username = "user",
            Password = "private-password", Pooling = false, SslMode = KingbaseSslMode.Disable,
            TargetSessionAttributes = target
        };
        builder["Port"] = string.Join(",", ports.Select(port => port.ToString(CultureInfo.InvariantCulture)));
        return builder;
    }

    static int Port(LoopbackListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    static async Task HandshakeAsync(Stream stream, CancellationToken token)
    {
        await ReadStartupAsync(stream, token);
        await stream.WriteAsync(Join(Frame('R', Int32(0)), Status("client_encoding", "UTF8"), Status("server_version", "14"),
            Status("database_mode", "pg"), Status("standard_conforming_strings", "on"), Frame('K', Join(Int32(1), Int32(2))), Ready()), token);
        Assert.Equal("SELECT pg_catalog.version();", await ReadQueryAsync(stream, token));
        await stream.WriteAsync(Scalar(Product), token);
    }

    static async Task HandshakeAndRoleAsync(Stream stream, string recovery, string readOnly, CancellationToken token)
    {
        await HandshakeAsync(stream, token);
        Assert.Equal("SELECT pg_catalog.pg_is_in_recovery(), pg_catalog.current_setting('transaction_read_only')",
            await ReadQueryAsync(stream, token));
        await stream.WriteAsync(Join(Description(2, 25, -1), Row([recovery, readOnly]), Complete(), Ready()), token);
    }

    static Task RejectingEndpointAsync(LoopbackListener listener, string recovery, string readOnly, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            using var stream = client.GetStream();
            await HandshakeAndRoleAsync(stream, recovery, readOnly, token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], token));
        }, token);

    static Task AcceptingEndpointAsync(LoopbackListener listener, string recovery, string readOnly, CancellationToken token, bool expectRole = true) =>
        Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            using var stream = client.GetStream();
            if (expectRole) await HandshakeAndRoleAsync(stream, recovery, readOnly, token);
            else await HandshakeAsync(stream, token);
            Assert.Contains("FROM sys_catalog.sys_type", await ReadQueryAsync(stream, token));
            await stream.WriteAsync(Catalog(), token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], token));
        }, token);

    [Fact]
    public async Task PrimaryTargetSkipsAStandbyEndpointAndUsesTheNextPrimary()
    {
        using var standby = Listen();
        using var primary = Listen();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var first = RejectingEndpointAsync(standby, "t", "off", guard.Token);
        var second = AcceptingEndpointAsync(primary, "f", "off", guard.Token);
        var settings = Settings(KingbaseTargetSessionAttributes.Primary, Port(standby), Port(primary));
        using (var session = await PgPhysicalSession.OpenAsync(settings.ConnectionString, guard.Token))
            Assert.Equal("14", session.Identity.StartupVersion);
        await Task.WhenAll(first, second).WaitAsync(guard.Token);
    }

    [Theory]
    [InlineData("t", "off")]
    [InlineData("f", "on")]
    public async Task ReadOnlyTargetRejectsAWritablePrimary(string recovery, string readOnly)
    {
        using var writable = Listen();
        using var readOnlyListener = Listen();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var first = RejectingEndpointAsync(writable, "f", "off", guard.Token);
        var second = AcceptingEndpointAsync(readOnlyListener, recovery, readOnly, guard.Token);
        var settings = Settings(KingbaseTargetSessionAttributes.ReadOnly, Port(writable), Port(readOnlyListener));
        using (var session = await PgPhysicalSession.OpenAsync(settings.ConnectionString, guard.Token))
            Assert.Equal("14", session.Identity.StartupVersion);
        await Task.WhenAll(first, second).WaitAsync(guard.Token);
    }

    [Fact]
    public async Task PreferPrimaryRetriesTheFirstStandbyAsAFallback()
    {
        using var first = Listen();
        using var second = Listen();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var firstPeer = Task.Run(async () =>
        {
            await RejectingEndpointAsync(first, "t", "on", guard.Token);
            await AcceptingEndpointAsync(first, "t", "on", guard.Token, expectRole: false);
        }, guard.Token);
        var secondPeer = RejectingEndpointAsync(second, "t", "on", guard.Token);
        var settings = Settings(KingbaseTargetSessionAttributes.PreferPrimary, Port(first), Port(second));
        using (var session = await PgPhysicalSession.OpenAsync(settings.ConnectionString, guard.Token))
            Assert.Equal("14", session.Identity.StartupVersion);
        await Task.WhenAll(firstPeer, secondPeer).WaitAsync(guard.Token);
    }

    [Fact]
    public void BuilderParsesTargetSessionAttributesAndRejectsUnknownValues()
    {
        var builder = new KingbaseConnectionStringBuilder(
            "Host=h;Database=d;Username=u;Target Session Attributes=prefer-primary");
        Assert.Equal(KingbaseTargetSessionAttributes.PreferPrimary, builder.TargetSessionAttributes);
        Assert.Equal(KingbaseTargetSessionAttributes.PreferPrimary,
            new KingbaseConnectionStringBuilder(builder.ConnectionString).TargetSessionAttributes);
        Assert.Throws<ArgumentException>(() =>
            _ = new KingbaseConnectionStringBuilder("Host=h;Database=d;Username=u;Target Session Attributes=nearest"));
    }

    [Fact]
    public async Task StrictTargetRejectsPostOpenRoleSwitchBeforeSendingTheCommand()
    {
        using var listener = Listen();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var connection = new KingbaseConnection(Settings(KingbaseTargetSessionAttributes.Primary, Port(listener)).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = client.GetStream();
            await HandshakeAndRoleAsync(stream, "f", "off", guard.Token);
            Assert.Contains("FROM sys_catalog.sys_type", await ReadQueryAsync(stream, guard.Token));
            await stream.WriteAsync(Catalog(), guard.Token);
            Assert.Equal("SELECT pg_catalog.pg_is_in_recovery(), pg_catalog.current_setting('transaction_read_only')",
                await ReadQueryAsync(stream, guard.Token));
            await stream.WriteAsync(Join(Description(2, 25, -1), Row(["t", "off"]), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("SELECT 42", connection);
        await Assert.ThrowsAsync<IOException>(() => command.ExecuteScalarAsync(guard.Token));
        Assert.Equal(ConnectionState.Broken, connection.State);
        connection.Close();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task StrictTargetMatchingRoleAllowsTheCommandAfterRevalidation()
    {
        using var listener = Listen();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var connection = new KingbaseConnection(Settings(KingbaseTargetSessionAttributes.Primary, Port(listener)).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = client.GetStream();
            await HandshakeAndRoleAsync(stream, "f", "off", guard.Token);
            Assert.Contains("FROM sys_catalog.sys_type", await ReadQueryAsync(stream, guard.Token));
            await stream.WriteAsync(Catalog(), guard.Token);
            Assert.Equal("SELECT pg_catalog.pg_is_in_recovery(), pg_catalog.current_setting('transaction_read_only')",
                await ReadQueryAsync(stream, guard.Token));
            await stream.WriteAsync(Join(Description(2, 25, -1), Row(["f", "off"]), Complete(), Ready()), guard.Token);
            var frames = await ReadExtended(stream, guard.Token);
            Assert.Contains("SELECT 42\0", System.Text.Encoding.UTF8.GetString(frames[0]));
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), Description(1, 6002, 4), Row(["42"]), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("SELECT 42", connection);
        Assert.Equal(42, await command.ExecuteScalarAsync(guard.Token));
        connection.Close();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task StrictTargetRoleProbePermissionDeniedPreservesServerSqlState()
    {
        using var listener = Listen();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var connection = new KingbaseConnection(Settings(KingbaseTargetSessionAttributes.Primary, Port(listener)).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = client.GetStream();
            await HandshakeAsync(stream, guard.Token);
            Assert.Equal("SELECT pg_catalog.pg_is_in_recovery(), pg_catalog.current_setting('transaction_read_only')",
                await ReadQueryAsync(stream, guard.Token));
            await stream.WriteAsync(Join(Frame('E', System.Text.Encoding.UTF8.GetBytes("SERROR\0C42501\0Mprivate-role-error\0\0")), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        var error = await Assert.ThrowsAsync<KingbaseException>(() => connection.OpenAsync(guard.Token));
        Assert.Equal("42501", error.SqlState);
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task StrictTargetMalformedRoleProbeRejectsAsIOException()
    {
        using var listener = Listen();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var connection = new KingbaseConnection(Settings(KingbaseTargetSessionAttributes.Primary, Port(listener)).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = client.GetStream();
            await HandshakeAsync(stream, guard.Token);
            Assert.Equal("SELECT pg_catalog.pg_is_in_recovery(), pg_catalog.current_setting('transaction_read_only')",
                await ReadQueryAsync(stream, guard.Token));
            await stream.WriteAsync(Join(Description(1, 25, -1), Row(["f"]), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => connection.OpenAsync(guard.Token));
        Assert.Contains("invalid role probe result", error.Message, StringComparison.Ordinal);
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task StrictTargetRetiresAPooledPhysicalSessionAfterPostOpenMismatch()
    {
        using var listener = Listen();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var settings = Settings(KingbaseTargetSessionAttributes.Primary, Port(listener));
        settings.Pooling = true;
        using var connection = new KingbaseConnection(settings.ConnectionString);
        var peer = Task.Run(async () =>
        {
            using (var client = await listener.AcceptTcpClientAsync(guard.Token))
            using (var stream = client.GetStream())
            {
                await HandshakeAndRoleAsync(stream, "f", "off", guard.Token);
                Assert.Contains("FROM sys_catalog.sys_type", await ReadQueryAsync(stream, guard.Token));
                await stream.WriteAsync(Catalog(), guard.Token);
                await PgSessionResetTests.Capture(stream, guard.Token);
                Assert.Equal("SELECT pg_catalog.pg_is_in_recovery(), pg_catalog.current_setting('transaction_read_only')",
                    await ReadQueryAsync(stream, guard.Token));
                await stream.WriteAsync(Join(Description(2, 25, -1), Row(["t", "off"]), Complete(), Ready()), guard.Token);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
            }
            using (var client = await listener.AcceptTcpClientAsync(guard.Token))
            using (var stream = client.GetStream())
            {
                await HandshakeAndRoleAsync(stream, "f", "off", guard.Token);
                Assert.Contains("FROM sys_catalog.sys_type", await ReadQueryAsync(stream, guard.Token));
                await stream.WriteAsync(Catalog(), guard.Token);
                await PgSessionResetTests.Capture(stream, guard.Token);
            }
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using (var command = new KingbaseCommand("SELECT 42", connection))
            await Assert.ThrowsAsync<IOException>(() => command.ExecuteScalarAsync(guard.Token));
        connection.Close();
        await connection.OpenAsync(guard.Token);
        Assert.Equal(ConnectionState.Open, connection.State);
        connection.Close();
        await peer.WaitAsync(guard.Token);
    }
}
