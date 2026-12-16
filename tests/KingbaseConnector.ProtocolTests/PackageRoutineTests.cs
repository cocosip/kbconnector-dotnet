using System.Data;
using System.Text;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>Q12: Oracle-mode package routines accept quoted schema.package.routine names.</summary>
public sealed class PackageRoutineTests
{
    static byte[] NamedDescription(string name, uint typeOid, short size) => Frame('T', Join([(byte)0, (byte)1],
        Join(Encoding.UTF8.GetBytes(name + "\0"), new byte[6], Int32(unchecked((int)typeOid)),
            [(byte)(size >> 8), (byte)size], Int32(-1), [(byte)0, (byte)0])));

    [Fact]
    public async Task PackageFunctionQuotesThreePartsAndMapsScalarOutput()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            var frames = await ReadExtended(stream, guard.Token);
            Assert.Contains("SELECT * FROM \"kb_schema\".\"kb_pkg\".\"twice\"($1)", Encoding.UTF8.GetString(frames[0]), StringComparison.Ordinal);
            var typeOid = (uint)((frames[0][^4] << 24) | (frames[0][^3] << 16) | (frames[0][^2] << 8) | frames[0][^1]);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), NamedDescription("twice", typeOid, 4),
                Row(["42"]), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("kb_schema.kb_pkg.twice", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddWithValue("x", 21);
        var doubled = new KingbaseParameter("twice", DbType.Int32) { Direction = ParameterDirection.Output };
        command.Parameters.Add(doubled);
        await command.ExecuteNonQueryAsync(guard.Token);
        Assert.Equal(42, doubled.Value);
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task PackageProcedureRejectionRetriesAsQuotedThreePartCall()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(guard.Token); using var stream = client.GetStream();
            await Initialize(stream, guard.Token);
            var first = await ReadExtended(stream, guard.Token);
            Assert.Contains("SELECT * FROM \"kb_schema\".\"kb_pkg\".\"bump\"($1)", Encoding.UTF8.GetString(first[0]), StringComparison.Ordinal);
            await stream.WriteAsync(Join(Frame('E', Encoding.ASCII.GetBytes("SERROR\0C42809\0Mprivate-error\0\0")), Ready()), guard.Token);
            var second = await ReadExtended(stream, guard.Token);
            Assert.Contains("CALL \"kb_schema\".\"kb_pkg\".\"bump\"($1)", Encoding.UTF8.GetString(second[0]), StringComparison.Ordinal);
            var typeOid = (uint)((second[0][^4] << 24) | (second[0][^3] << 16) | (second[0][^2] << 8) | second[0][^1]);
            await stream.WriteAsync(Join(Frame('1'), Frame('2'), NamedDescription("x", typeOid, 4),
                Row(["42"]), Complete(), Ready()), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("kb_schema.kb_pkg.bump", connection) { CommandType = CommandType.StoredProcedure };
        var value = new KingbaseParameter { ParameterName = "x", Direction = ParameterDirection.InputOutput, Value = 21 };
        command.Parameters.Add(value);
        await command.ExecuteNonQueryAsync(guard.Token);
        Assert.Equal(42, value.Value);
        connection.Close(); await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task RoutineNamesAllowThreePartsAndRejectMalformedOrLongerNames()
    {
        using var connection = new KingbaseConnection("Host=localhost;Database=test;Username=test");
        using (var valid = new KingbaseCommand("a.b.c", connection) { CommandType = CommandType.StoredProcedure })
        {
            valid.Parameters.Add(new KingbaseParameter { ParameterName = "r", Direction = ParameterDirection.ReturnValue });
            await Assert.ThrowsAsync<NotSupportedException>(() => valid.ExecuteScalarAsync());
        }
        foreach (var name in new[] { "a.b.c.d", ".b.c", "a..c", "a.b.", "a.b. c" })
        {
            using var invalid = new KingbaseCommand(name, connection) { CommandType = CommandType.StoredProcedure };
            await Assert.ThrowsAsync<ArgumentException>(() => invalid.ExecuteScalarAsync());
        }
    }
}
