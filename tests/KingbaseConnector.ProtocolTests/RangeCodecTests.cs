using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTextCodecsTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E112: a catalogued range type keeps its validated bracket text.</summary>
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
            // The built-in range container and a declared range over text in its own schema.
            new(8006, 90, "int4range", -1, 'r', 'R', 0, 0, 0, -1),
            new(8007, 92, "textrange", -1, 'r', 'R', 0, 0, 0, -1, "public")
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
    public async Task RangeTextKeepsItsStructureAndExactValue(string text)
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Equal(typeof(string), codecs.GetFieldType(8006));
        Assert.Equal(typeof(string), codecs.GetProviderSpecificFieldType(8006));
        Assert.Equal(text, codecs.Decode(8006, text));
        Assert.Equal(text, codecs.DecodeStreaming(8006, text, null, null, provider: false));
        Assert.Equal(text, codecs.DecodeStreaming(8006, text, null, null, provider: true));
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
    public async Task RangeInputRequiresItsTextFormAndKeepsNullApart()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Same(DBNull.Value, codecs.Decode(8006, null));
        Assert.Null(codecs.Encode(8006, null));
        Assert.Throws<InvalidCastException>(() => codecs.Encode(8006, 1));
    }

    // A declared range carries a subtype but the same bracket grammar, so it shares the text contract.
    [Fact]
    public async Task DeclaredRangesInTheirOwnSchemaUseTheSameTextContract()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Equal(typeof(string), codecs.GetFieldType(8007));
        Assert.Equal("[\"a,b\",c)", codecs.Decode(8007, "[\"a,b\",c)"));
        Assert.Equal("empty", codecs.Decode(8007, "empty"));
    }
}
