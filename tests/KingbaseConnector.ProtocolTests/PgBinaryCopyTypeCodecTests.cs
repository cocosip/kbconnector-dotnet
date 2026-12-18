using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E238: catalog-named binary COPY codecs for arrays and validation failures.</summary>
public sealed class PgBinaryCopyTypeCodecTests
{
    static async Task<(PgTypeCatalog Catalog, uint IntArray, uint TextArray)> Catalog()
    {
        var catalog = await PgTextCodecsTests.LoadCatalog(
        [
            new PgTypeDescription(7000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
            new PgTypeDescription(7001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
            new PgTypeDescription(7002, 90, "int4", 4, 'b', 'N', 0, 0, 7100, -1),
            new PgTypeDescription(7003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
            new PgTypeDescription(7004, 90, "text", -1, 'b', 'S', 0, 0, 7101, -1),
            new PgTypeDescription(7005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1),
            new PgTypeDescription(7100, 90, "_int4", -1, 'b', 'A', 0, 7002, 0, -1),
            new PgTypeDescription(7101, 90, "_text", -1, 'b', 'A', 0, 7004, 0, -1)
        ]);
        return (catalog, 7100, 7101);
    }

    [Fact]
    public async Task ResolveNamesAcceptsCatalogAndArraySyntax()
    {
        var (catalog, intArray, textArray) = await Catalog();
        Assert.Equal(new[] { intArray, textArray }, PgBinaryCopyTypeCodec.ResolveNames(catalog, ["pg_catalog._int4", "pg_catalog.text[]"]));
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyTypeCodec.ResolveNames(catalog, ["pg_catalog.no_such"]));
    }

    [Fact]
    public async Task IntArrayRoundTripsThroughBinaryCopyLayout()
    {
        var (catalog, intArray, _) = await Catalog();
        var bytes = PgBinaryCopyTypeCodec.Encode(catalog, intArray, new[] { 1, 2, -3 }, 1024);
        Assert.NotNull(bytes);
        Assert.Equal(new[] { 1, 2, -3 }, Assert.IsType<int[]>(PgBinaryCopyTypeCodec.Decode(catalog, intArray, bytes!)));
    }

    [Fact]
    public async Task TextArrayPreservesNullsQuotesAndCommas()
    {
        var (catalog, _, textArray) = await Catalog();
        var expected = new string?[] { "a", null, "NULL", "b,c", "q\"\\z" };
        var bytes = PgBinaryCopyTypeCodec.Encode(catalog, textArray, expected, 1024);
        Assert.Equal(expected, Assert.IsType<string[]>(PgBinaryCopyTypeCodec.Decode(catalog, textArray, bytes!)));
    }

    [Fact]
    public async Task EmptyAndNullArraysStayDistinct()
    {
        var (catalog, intArray, _) = await Catalog();
        Assert.Null(PgBinaryCopyTypeCodec.Encode(catalog, intArray, null, 1024));
        Assert.Null(PgBinaryCopyTypeCodec.Encode(catalog, intArray, DBNull.Value, 1024));
        var bytes = PgBinaryCopyTypeCodec.Encode(catalog, intArray, Array.Empty<int>(), 1024);
        Assert.Empty(Assert.IsType<int[]>(PgBinaryCopyTypeCodec.Decode(catalog, intArray, bytes!)));
    }

    [Fact]
    public async Task TwoDimensionalArraysRoundTrip()
    {
        var (catalog, intArray, textArray) = await Catalog();
        var ints = new int[2, 2] { { 1, 2 }, { 3, 4 } };
        var decodedInts = Assert.IsType<int[,]>(PgBinaryCopyTypeCodec.Decode(catalog, intArray,
            PgBinaryCopyTypeCodec.Encode(catalog, intArray, ints, 1024)!));
        Assert.Equal(ints, decodedInts);
        var texts = new string?[2, 2] { { "a", null }, { "b,c", "q\"\\" } };
        var decodedTexts = Assert.IsType<string[,]>(PgBinaryCopyTypeCodec.Decode(catalog, textArray,
            PgBinaryCopyTypeCodec.Encode(catalog, textArray, texts, 1024)!));
        Assert.Equal(texts, decodedTexts);
    }

    [Fact]
    public async Task NullValueTypeArrayElementAndBudgetReject()
    {
        var (catalog, intArray, _) = await Catalog();
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyTypeCodec.Encode(catalog, intArray, new int?[] { 1, null }, 1024));
        Assert.Throws<ArgumentException>(() => PgBinaryCopyTypeCodec.Encode(catalog, intArray, new[] { 1, 2 }, 10));
    }

    [Fact]
    public async Task MalformedArrayLayoutsReject()
    {
        var (catalog, intArray, _) = await Catalog();
        Assert.Throws<IOException>(() => PgBinaryCopyTypeCodec.Decode(catalog, intArray, new byte[12]));
        var bytes = PgBinaryCopyTypeCodec.Encode(catalog, intArray, new[] { 1 }, 1024)!;
        bytes[11] = 0; // wrong element OID
        Assert.Throws<IOException>(() => PgBinaryCopyTypeCodec.Decode(catalog, intArray, bytes));
        var truncated = PgBinaryCopyTypeCodec.Encode(catalog, intArray, new[] { 1 }, 1024)!;
        Assert.Throws<IOException>(() => PgBinaryCopyTypeCodec.Decode(catalog, intArray, truncated[..^1]));
    }
}
