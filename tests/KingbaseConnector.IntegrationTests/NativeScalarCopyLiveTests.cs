using System.Data;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.IntegrationTests;

// E114 LIVE: binary COPY carries the native scalar field layouts of the compatibility modes.
public sealed class NativeScalarCopyLiveTests
{
    [LiveTheory(true)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    public Task MySqlNativeScalarsRoundTripThroughBinaryCopy(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = await Open(settings, token);
        await Execute(connection, "CREATE TEMPORARY TABLE kb_native_copy(a sys.tinyint, b sys.uint4, c sys.uint8, " +
            "d sys.varcharbyte, e sys.bpcharbyte)", token);
        KingbaseDbType[] selectors = [KingbaseDbType.SignedTinyint, KingbaseDbType.UnsignedInteger,
            KingbaseDbType.UnsignedBigint, KingbaseDbType.VarcharByte, KingbaseDbType.CharByte];
        await using (var import = await connection.BeginBinaryImportAsync(
            "COPY kb_native_copy(a, b, c, d, e) FROM STDIN (FORMAT binary)", selectors, token))
        {
            await import.WriteRowAsync([(sbyte)-5, uint.MaxValue, ulong.MaxValue, "abc", "abc"], token);
            await import.WriteRowAsync([null, null, null, null, null], token);
            Assert.Equal(2UL, await import.CompleteAsync(token));
        }
        await using (var select = new KingbaseCommand(
            "SELECT (a)::text, (b)::text, (c)::text, (d)::text, (e)::text FROM kb_native_copy", connection))
        {
            await using var reader = await select.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("-5", reader.GetString(0));
            Assert.Equal("4294967295", reader.GetString(1));
            Assert.Equal("18446744073709551615", reader.GetString(2));
            Assert.Equal("abc", reader.GetString(3));
            Assert.Equal("abc", reader.GetString(4));
            Assert.True(await reader.ReadAsync(token));
            Assert.True(reader.IsDBNull(0));
            Assert.False(await reader.ReadAsync(token));
        }

        await using var export = await connection.BeginBinaryExportAsync(
            "COPY (SELECT a, b, c, d, e FROM kb_native_copy) TO STDOUT (FORMAT binary)", selectors, token);
        var first = await export.ReadRowAsync(token);
        Assert.NotNull(first);
        Assert.Equal((sbyte)-5, first![0]);
        Assert.Equal(uint.MaxValue, first[1]);
        Assert.Equal(ulong.MaxValue, first[2]);
        Assert.Equal("abc", first[3]);
        Assert.Equal("abc", first[4]);
        var second = await export.ReadRowAsync(token);
        Assert.NotNull(second);
        Assert.All(second!, value => Assert.Equal(DBNull.Value, value));
        Assert.Null(await export.ReadRowAsync(token));
        Assert.Equal(2UL, export.RowsCopied);
    });

    [LiveTheory(true)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task SqlServerNativeScalarsRoundTripThroughBinaryCopy(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = await Open(settings, token);
        await Execute(connection, "CREATE TEMPORARY TABLE kb_native_copy(a sys.tinyint, b sys.bit, c sys.nchar(10), " +
            "d sys.nvarchar(10), e sys.varcharbyte, f sys.bpcharbyte)", token);
        KingbaseDbType[] selectors = [KingbaseDbType.UnsignedTinyint, KingbaseDbType.SqlServerBit, KingbaseDbType.NChar,
            KingbaseDbType.NVarchar, KingbaseDbType.VarcharByte, KingbaseDbType.CharByte];
        await using (var import = await connection.BeginBinaryImportAsync(
            "COPY kb_native_copy(a, b, c, d, e, f) FROM STDIN (FORMAT binary)", selectors, token))
        {
            await import.WriteRowAsync([(byte)250, true, "abc", "abc", "abc", "abc"], token);
            await import.WriteRowAsync([(byte)0, false, "abc", "", "", ""], token);
            Assert.Equal(2UL, await import.CompleteAsync(token));
        }
        await using (var select = new KingbaseCommand(
            "SELECT (a)::text, (b)::text, (c)::text, (d)::text, (e)::text, (f)::text FROM kb_native_copy ORDER BY a", connection))
        {
            await using var reader = await select.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("0", reader.GetString(0));
            Assert.Equal("0", reader.GetString(1));
            Assert.Equal("abc       ", reader.GetString(2));
            Assert.Equal("", reader.GetString(3));
            Assert.Equal("", reader.GetString(4));
            Assert.Equal("", reader.GetString(5));
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("250", reader.GetString(0));
            Assert.Equal("1", reader.GetString(1));
            Assert.Equal("abc       ", reader.GetString(2));
            Assert.Equal("abc", reader.GetString(3));
            Assert.Equal("abc", reader.GetString(4));
            Assert.Equal("abc", reader.GetString(5));
            Assert.False(await reader.ReadAsync(token));
        }
        await using var export = await connection.BeginBinaryExportAsync(
            "COPY (SELECT a, b, c, d, e, f FROM kb_native_copy ORDER BY a) TO STDOUT (FORMAT binary)", selectors, token);
        var first = await export.ReadRowAsync(token);
        Assert.NotNull(first);
        Assert.Equal((byte)0, first![0]);
        Assert.Equal(false, first[1]);
        Assert.Equal("abc       ", first[2]);
        Assert.Equal("", first[3]);
        var second = await export.ReadRowAsync(token);
        Assert.NotNull(second);
        Assert.Equal((byte)250, second![0]);
        Assert.Equal(true, second[1]);
        Assert.Equal("abc       ", second[2]);
        Assert.Equal("abc", second[3]);
        Assert.Null(await export.ReadRowAsync(token));
    });

    [LiveTheory(true)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    public Task OracleByteTextTypesRoundTripThroughBinaryCopy(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = await Open(settings, token);
        await Execute(connection, "CREATE TEMPORARY TABLE kb_native_copy(a sys.varcharbyte, b sys.bpcharbyte)", token);
        KingbaseDbType[] selectors = [KingbaseDbType.VarcharByte, KingbaseDbType.CharByte];
        await using (var import = await connection.BeginBinaryImportAsync(
            "COPY kb_native_copy(a, b) FROM STDIN (FORMAT binary)", selectors, token))
        {
            await import.WriteRowAsync(["abc", "abc"], token);
            Assert.Equal(1UL, await import.CompleteAsync(token));
        }
        await using (var select = new KingbaseCommand("SELECT (a)::text, (b)::text FROM kb_native_copy", connection))
        {
            await using var reader = await select.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("abc", reader.GetString(0));
            Assert.Equal("abc", reader.GetString(1));
            Assert.False(await reader.ReadAsync(token));
        }
        await using var export = await connection.BeginBinaryExportAsync(
            "COPY (SELECT a, b FROM kb_native_copy) TO STDOUT (FORMAT binary)", selectors, token);
        var row = await export.ReadRowAsync(token);
        Assert.NotNull(row);
        Assert.Equal("abc", row![0]);
        Assert.Equal("abc", row[1]);
        Assert.Null(await export.ReadRowAsync(token));
    });

    [LiveTheory(true)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    public Task NativeLobRoundTripsThroughBinaryCopy(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = await Open(settings, token);
        var schema = mode == KingbaseCompatibilityMode.Oracle ? "pg_catalog" : "sys";
        await Execute(connection, "CREATE TEMPORARY TABLE kb_native_lob(b " + schema + ".blob, c " + schema + ".clob, n " +
            schema + ".nclob)", token);
        KingbaseDbType[] selectors = [KingbaseDbType.Blob, KingbaseDbType.Clob, KingbaseDbType.NClob];
        var binary = new byte[] { 0, 1, 127, 255 };
        var text = "O'Brien 界\\n";
        await using (var import = await connection.BeginBinaryImportAsync(
            "COPY kb_native_lob(b, c, n) FROM STDIN (FORMAT binary)", selectors, token))
        {
            await import.WriteRowAsync([binary, text, text], token);
            await import.WriteRowAsync([null, null, null], token);
            Assert.Equal(2UL, await import.CompleteAsync(token));
        }
        await using var export = await connection.BeginBinaryExportAsync(
            "COPY (SELECT b, c, n FROM kb_native_lob) TO STDOUT (FORMAT binary)", selectors, token);
        var first = await export.ReadRowAsync(token);
        Assert.NotNull(first);
        Assert.Equal(binary, first![0]);
        Assert.Equal(text, first[1]);
        Assert.Equal(text, first[2]);
        var second = await export.ReadRowAsync(token);
        Assert.NotNull(second);
        Assert.All(second!, value => Assert.Equal(DBNull.Value, value));
        Assert.Null(await export.ReadRowAsync(token));
    });

    // The selector names a native identity that its mode does not define, so the refusal happens before the copy starts.
    [LiveTheory(true)]
    [InlineData(KingbaseCompatibilityMode.MySql, KingbaseDbType.SqlServerBit)]
    [InlineData(KingbaseCompatibilityMode.SqlServer, KingbaseDbType.SignedTinyint)]
    [InlineData(KingbaseCompatibilityMode.MySql, KingbaseDbType.UnsignedTinyint)]
    public Task ForeignNativeSelectorIsRefusedBeforeTheCopyStarts(KingbaseCompatibilityMode mode, KingbaseDbType selector) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            await using var connection = await Open(settings, token);
            var error = await Assert.ThrowsAsync<NotSupportedException>(() => connection.BeginBinaryImportAsync(
                "COPY kb_absent(a) FROM STDIN (FORMAT binary)", [selector], token));
            Assert.Contains("binary COPY base type is unavailable", error.Message, StringComparison.Ordinal);
            Assert.Equal(ConnectionState.Open, connection.State);
        });

    static async Task Execute(KingbaseConnection connection, string sql, CancellationToken token)
    {
        await using var command = new KingbaseCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    static async Task<KingbaseConnection> Open(KingbaseConnectionStringBuilder settings, CancellationToken token)
    {
        var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        return connection;
    }
}
