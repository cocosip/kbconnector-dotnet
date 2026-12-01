using System.Data;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTextCodecsTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E100: array values decode and encode through their element codec.</summary>
public sealed class ArrayCodecTests
{
    const uint Int4 = 8002, Int4Array = 8005, Text = 8004, TextArray = 8006;

    static async Task<PgTypeCatalog> Catalog()
    {
        PgTypeDescription[] types =
        [
            new(8000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
            new(8001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
            new(Int4, 90, "int4", 4, 'b', 'N', 0, 0, Int4Array, -1),
            new(8003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
            new(Text, 90, "text", -1, 'b', 'S', 0, 0, TextArray, -1),
            new(8007, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1),
            new(Int4Array, 90, "int4[]", -1, 'b', 'A', 0, Int4, 0, -1),
            new(TextArray, 90, "text[]", -1, 'b', 'A', 0, Text, 0, -1)
        ];
        return await LoadCatalog(types);
    }

    [Fact]
    public async Task ElementsDecodeAndEncodeThroughTheElementCodec()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Equal(typeof(int[]), codecs.GetFieldType(Int4Array));
        Assert.Equal(new[] { 1, 2, 3 }, Assert.IsType<int[]>(codecs.Decode(Int4Array, "{1,2,3}")));
        Assert.Equal(new[] { "a,b", "c\"d", null }, Assert.IsType<string[]>(codecs.Decode(TextArray, "{\"a,b\",\"c\\\"d\",NULL}")));
        Assert.Empty(Assert.IsType<int[]>(codecs.Decode(Int4Array, "{}")));
        Assert.Equal("{\"1\",\"2\"}", codecs.Encode(Int4Array, new[] { 1, 2 }));
        Assert.Equal("{\"a\",NULL}", codecs.Encode(TextArray, new[] { "a", null }));
        Assert.Equal(new[] { 1, 2 }, Assert.IsType<int[]>(codecs.Decode(Int4Array, codecs.Encode(Int4Array, new[] { 1, 2 })!)));
    }

    [Fact]
    public async Task NestedAndNullElementsRejectWithTheReason()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Throws<NotSupportedException>(() => codecs.Decode(Int4Array, "{{1,2},{3,4}}"));
        Assert.Throws<NotSupportedException>(() => codecs.Decode(Int4Array, "{1,NULL}"));
        Assert.Throws<FormatException>(() => codecs.Decode(Int4Array, "{1,2"));
    }

    [Fact]
    public async Task ArrayParametersBindThroughTheirElementType()
    {
        var catalog = await Catalog();
        var collection = new KingbaseParameterCollection();
        collection.Add(new KingbaseParameter("p", new[] { 1, 2 }));
        var bindings = PgParameterBindings.Create("SELECT :p", collection, catalog, KingbaseCompatibilityMode.PostgreSql, true);
        Assert.Equal(Int4Array, Assert.Single(bindings.Parameters).TypeOid);
        collection.Clear();

        collection.Add(new KingbaseParameter("p", new[] { "a", null }) { DataTypeName = "text[]" });
        bindings = PgParameterBindings.Create("SELECT :p", collection, catalog, KingbaseCompatibilityMode.PostgreSql, true);
        Assert.Equal(TextArray, Assert.Single(bindings.Parameters).TypeOid);
        collection.Clear();

        collection.Add(new KingbaseParameter("p", new object[] { 1 }));
        Assert.Throws<NotSupportedException>(() =>
            PgParameterBindings.Create("SELECT :p", collection, catalog, KingbaseCompatibilityMode.PostgreSql, true));
    }
}
