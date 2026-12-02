using KingbaseConnector;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTextCodecsTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E113: a catalogued range type keeps its boundaries as a CLR range value.</summary>
public sealed class RangeCodecTests
{
    static async Task<PgTypeCatalog> Catalog()
    {
        PgTypeDescription[] types =
        [
            new(8000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
            new(8001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
            new(8002, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
            new(8003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
            new(8004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
            new(8005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1),
            // The built-in range container, its array, and a declared range over text in its own schema.
            new(8006, 90, "int4range", -1, 'r', 'R', 0, 0, 0, -1),
            new(8007, 92, "textrange", -1, 'r', 'R', 0, 0, 0, -1, "public"),
            new(8008, 90, "_int4range", -1, 'b', 'A', 0, 8006, 0, -1)
        ];
        return await LoadCatalog(types);
    }

    [Theory]
    [InlineData("[1,10)")]
    [InlineData("empty")]
    [InlineData("(,6)")]
    [InlineData("(,)")]
    [InlineData("[1,)")]
    [InlineData("[1,10]")]
    [InlineData("(,5]")]
    [InlineData("[\"a,b\",\"c\"\"d\")")]
    [InlineData("[\"a\\\\b\",c)")]
    [InlineData("[\"\",\"\")")]
    public async Task RangeTextRoundTripsThroughTheValue(string text)
    {
        var codecs = new PgTextCodecs(await Catalog());
        var expected = KingbaseRange.Parse(text);
        Assert.Equal(typeof(KingbaseRange), codecs.GetFieldType(8006));
        Assert.Equal(typeof(KingbaseRange), codecs.GetProviderSpecificFieldType(8006));
        Assert.Equal(expected, codecs.Decode(8006, text));
        Assert.Equal(expected, codecs.DecodeStreaming(8006, text, null, null, provider: false));
        Assert.Equal(expected, codecs.DecodeStreaming(8006, text, null, null, provider: true));
        Assert.Equal(text, codecs.Decode(8006, text).ToString());
        Assert.Equal(expected.ToString(), codecs.Encode(8006, expected));
        Assert.Equal(text, codecs.Encode(8006, text));
    }

    [Theory]
    [InlineData("[1,10")]
    [InlineData("1,10)")]
    [InlineData("[1,10)junk")]
    [InlineData("[1 2,3)")]
    [InlineData("[]")]
    [InlineData("(,)x")]
    [InlineData("[1,,2)")]
    [InlineData("[\"a\"b,c)")]
    [InlineData("[,5)")]
    [InlineData("[1,]")]
    [InlineData("")]
    [InlineData("empty ")]
    [InlineData("(1,2")]
    public async Task MalformedRangeTextIsRejected(string text)
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Throws<FormatException>(() => codecs.Decode(8006, text));
        Assert.Throws<FormatException>(() => codecs.DecodeStreaming(8006, text, null, null, provider: false));
    }

    [Fact]
    public async Task RangeInputRequiresItsValueOrTextFormAndKeepsNullApart()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Same(DBNull.Value, codecs.Decode(8006, null));
        Assert.Null(codecs.Encode(8006, null));
        Assert.Throws<InvalidCastException>(() => codecs.Encode(8006, 1));
        Assert.Throws<InvalidCastException>(() => codecs.Encode(8006, new[] { "1" }));
    }

    // A range array carries one boundary value per element.
    [Fact]
    public async Task RangeArraysDecodeThroughTheirElementValue()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Equal(typeof(KingbaseRange[]), codecs.GetFieldType(8008));
        var values = Assert.IsType<KingbaseRange[]>(codecs.Decode(8008, "{\"[1,3)\",\"[5,7)\"}"));
        Assert.Equal(new[] { KingbaseRange.Parse("[1,3)"), KingbaseRange.Parse("[5,7)") }, values);
    }

    [Fact]
    public async Task ReaderExposesRangeColumnsAsValues()
    {
        using var reader = new KingbaseDataReader(
            [new PgTextResult([new PgColumnDescription("r", 0, 0, 8006, -1, -1)], [["[1,10)"], [null]], "SELECT 2")], await Catalog());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(typeof(KingbaseRange), reader.GetFieldType(0));
        Assert.Equal(typeof(KingbaseRange), reader.GetProviderSpecificFieldType(0));
        Assert.Equal("int4range", reader.GetDataTypeName(0));
        Assert.Equal(KingbaseRange.Parse("[1,10)"), reader.GetValue(0));
        Assert.Throws<InvalidCastException>(() => reader.GetString(0));
        Assert.True(await reader.ReadAsync());
        Assert.True(reader.IsDBNull(0));
        Assert.Same(DBNull.Value, reader.GetValue(0));
    }

    // A declared range carries a subtype but the same bracket grammar, so it shares the value contract.
    [Fact]
    public async Task DeclaredRangesInTheirOwnSchemaUseTheSameValueContract()
    {
        var codecs = new PgTextCodecs(await Catalog());
        var value = Assert.IsType<KingbaseRange>(codecs.Decode(8007, "[\"a,b\",c)"));
        Assert.Equal("a,b", value.Lower);
        Assert.Equal("c", value.Upper);
        Assert.True(value.LowerInclusive);
        Assert.False(value.UpperInclusive);
        Assert.Equal("[\"a,b\",c)", value.ToString());
        Assert.True(KingbaseRange.TryParse("[\"a,b\",c)", out var parsed));
        Assert.Equal(value, parsed);
    }
}
