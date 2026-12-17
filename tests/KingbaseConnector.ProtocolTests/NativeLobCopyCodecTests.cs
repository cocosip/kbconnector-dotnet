using KingbaseConnector;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>B02: native blob/clob/nclob selectors share the bytea/text binary COPY payloads.</summary>
public sealed class NativeLobCopyCodecTests
{
    static List<string?[]> MySqlRows() =>
    [
        NativeScalarTests.NativeRow(30000, "blob", "-1", 'U', "pg_catalog.byteain", "pg_catalog.blobout", 10005),
        NativeScalarTests.NativeRow(30001, "clob", "-1", 'S', "pg_catalog.textin", "pg_catalog.textout", 10004),
        NativeScalarTests.NativeRow(30002, "nclob", "-1", 'S', "pg_catalog.textin", "pg_catalog.textout", 10004)
    ];

    static List<string?[]> OracleRows() =>
    [
        OracleRow(30100, "blob", 'U', "pg_catalog.byteain", "pg_catalog.blobout", 10005),
        OracleRow(30101, "clob", 'S', "pg_catalog.textin", "pg_catalog.textout", 10004),
        OracleRow(30102, "nclob", 'S', "pg_catalog.textin", "pg_catalog.textout", 10004)
    ];

    static string?[] OracleRow(int oid, string name, char category, string input, string output, int baseOid) =>
        NativeScalarTests.DynamicRow(oid, "90", "pg_catalog", name, "-1", 'd', category, baseOid)
            .Concat(new string?[] { input, output, "t", "t" }).ToArray();

    [Fact]
    public async Task NativeLobSelectorsResolveInTheirNativeCatalogModesOnly()
    {
        var mySql = await NativeScalarTests.Load(KingbaseCompatibilityMode.MySql, nativeRows: MySqlRows());
        Assert.Equal(["bytea", "text", "text"], PgBinaryCopyCodec.Resolve(mySql,
            [KingbaseDbType.Blob, KingbaseDbType.Clob, KingbaseDbType.NClob]));
        var mySqlWithoutNclob = await NativeScalarTests.Load(KingbaseCompatibilityMode.MySql, nativeRows: MySqlRows().Take(2).ToList());
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(mySqlWithoutNclob, [KingbaseDbType.NClob]));

        var oracle = await NativeScalarTests.Load(KingbaseCompatibilityMode.Oracle, nativeRows: OracleRows());
        Assert.Equal(["bytea", "text", "text"], PgBinaryCopyCodec.Resolve(oracle,
            [KingbaseDbType.Blob, KingbaseDbType.Clob, KingbaseDbType.NClob]));

        var postgreSql = await NativeScalarTests.Load(KingbaseCompatibilityMode.PostgreSql);
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(postgreSql, [KingbaseDbType.Blob]));
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(postgreSql, [KingbaseDbType.Clob]));
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(postgreSql, [KingbaseDbType.NClob]));
    }

    [Fact]
    public void NativeLobPayloadsUseTheByteaAndTextBinaryLayouts()
    {
        var binary = new byte[] { 0, 1, 127, 255 };
        Assert.Equal(binary, PgBinaryCopyCodec.Encode("bytea", binary, 16)!);
        Assert.Equal(binary, PgBinaryCopyCodec.Decode("bytea", binary));
        var text = "O'Brien 界\\n";
        var encoded = PgBinaryCopyCodec.Encode("text", text, 1024)!;
        Assert.Equal(text, PgBinaryCopyCodec.Decode("text", encoded));

        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode("bytea", text, 1024));
        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode("text", binary, 1024));
        Assert.Throws<ArgumentException>(() => PgBinaryCopyCodec.Encode("bytea", binary, binary.Length - 1));
        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode("text", "a\0b", 1024));
    }
}
