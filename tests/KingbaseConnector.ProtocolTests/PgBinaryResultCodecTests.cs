using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E236: binary result array layout is converted into the existing array text codec.</summary>
public sealed class PgBinaryResultCodecTests
{
    static async Task<(PgTypeCatalog Catalog, uint Int4, uint Text, uint IntArray, uint TextArray)> Catalog()
    {
        var catalog = await PgTextCodecsTests.LoadCatalog(
        [
            new PgTypeDescription(7000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
            new PgTypeDescription(7001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
            new PgTypeDescription(7002, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
            new PgTypeDescription(7003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
            new PgTypeDescription(7004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
            new PgTypeDescription(7005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1),
            new PgTypeDescription(7100, 90, "_int4", -1, 'b', 'A', 0, 7002, 0, -1),
            new PgTypeDescription(7101, 90, "_text", -1, 'b', 'A', 0, 7004, 0, -1)
        ]);
        return (catalog, 7002, 7004, 7100, 7101);
    }

    [Fact]
    public async Task BinaryInt4ArrayConvertsToTextAndDecodes()
    {
        var (catalog, _, _, array, _) = await Catalog();
        Assert.True(PgBinaryResultCodecs.Supports(catalog, array));
        byte[] bytes =
        [
            0, 0, 0, 1, // ndim
            0, 0, 0, 0, // has null
            0, 0, 27, 90, // element OID 7002
            0, 0, 0, 2, // length
            0, 0, 0, 1, // lower bound
            0, 0, 0, 4, 0, 0, 0, 1,
            0, 0, 0, 4, 0, 0, 0, 2
        ];
        var text = PgBinaryResultCodecs.ToText(catalog, array, bytes);
        Assert.Equal("{\"1\",\"2\"}", text);
        Assert.Equal(new[] { 1, 2 }, new PgTextCodecs(catalog).Decode(array, text));
    }

    [Fact]
    public async Task BinaryTextArrayPreservesNullQuotedAndLowerBoundText()
    {
        var (catalog, _, _, _, array) = await Catalog();
        Assert.True(PgBinaryResultCodecs.Supports(catalog, array));
        byte[] bytes =
        [
            0, 0, 0, 1,
            0, 0, 0, 1, // has null
            0, 0, 27, 92, // element OID 7004
            0, 0, 0, 3,
            0, 0, 0, 2, // lower bound 2
            0, 0, 0, 2, (byte)'a', (byte)'b',
            255, 255, 255, 255, // NULL
            0, 0, 0, 4, (byte)'N', (byte)'U', (byte)'L', (byte)'L'
        ];
        var text = PgBinaryResultCodecs.ToText(catalog, array, bytes);
        Assert.Equal("[2:4]={\"ab\",NULL,\"NULL\"}", text);
        Assert.Equal(new string?[] { "ab", null, "NULL" }, new PgTextCodecs(catalog).Decode(array, text));
    }
}
