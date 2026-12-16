using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTextCodecsTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>T30: int2vector and oidvector use their space-separated server text form.</summary>
public sealed class VectorCodecTests
{
    const uint Int2 = 8001, Oid = 8002, Int2Vector = 8010, OidVector = 8011, Int2VectorArray = 8012;

    static async Task<PgTypeCatalog> Catalog()
    {
        PgTypeDescription[] types =
        [
            new(8000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
            new(Int2, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
            new(Oid, 90, "oid", 4, 'b', 'N', 0, 0, 0, -1),
            new(8003, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
            new(8004, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
            new(8005, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
            new(8006, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1),
            new(Int2Vector, 90, "int2vector", -1, 'b', 'A', 0, Int2, 0, -1),
            new(OidVector, 90, "oidvector", -1, 'b', 'A', 0, Oid, 0, -1),
            new(Int2VectorArray, 90, "_int2vector", -1, 'b', 'A', 0, Int2Vector, 0, -1)
        ];
        return await LoadCatalog(types);
    }

    [Fact]
    public async Task VectorsDecodeAndEncodeAsSpaceSeparatedValues()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Equal(typeof(short[]), codecs.GetFieldType(Int2Vector));
        Assert.Equal(typeof(short[]), codecs.GetProviderSpecificFieldType(Int2Vector));
        Assert.Equal(typeof(uint[]), codecs.GetFieldType(OidVector));
        Assert.Equal(new short[] { 1, -2, 32767 }, Assert.IsType<short[]>(codecs.Decode(Int2Vector, "1 -2 32767")));
        Assert.Equal(new short[] { 1, -2 }, Assert.IsType<short[]>(codecs.DecodeStreaming(Int2Vector, "1 -2", null, null, provider: false)));
        Assert.Empty(Assert.IsType<short[]>(codecs.Decode(Int2Vector, "")));
        Assert.Equal(new uint[] { 0, 4294967295 }, Assert.IsType<uint[]>(codecs.Decode(OidVector, "0 4294967295")));
        Assert.Same(DBNull.Value, codecs.Decode(Int2Vector, null));

        Assert.Equal("1 -2 32767", codecs.Encode(Int2Vector, new short[] { 1, -2, 32767 }));
        Assert.Equal("", codecs.Encode(Int2Vector, Array.Empty<short>()));
        Assert.Equal("0 4294967295", codecs.Encode(OidVector, new uint[] { 0, 4294967295 }));
        Assert.Null(codecs.Encode(Int2Vector, null));
        Assert.Equal(new short[] { 1, -2 }, Assert.IsType<short[]>(codecs.Decode(Int2Vector, codecs.Encode(Int2Vector, new short[] { 1, -2 }))));
    }

    [Theory]
    [InlineData("1  2")]
    [InlineData("1 ")]
    [InlineData(" 1")]
    [InlineData("1,x")]
    [InlineData("abc")]
    public async Task MalformedVectorTextIsRejected(string text)
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Throws<FormatException>(() => codecs.Decode(Int2Vector, text));
    }

    [Fact]
    public async Task VectorBoundsAndWrongInputAreRejected()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Throws<OverflowException>(() => codecs.Decode(Int2Vector, "32768"));
        Assert.Throws<OverflowException>(() => codecs.Decode(Int2Vector, "-32769"));
        Assert.Throws<FormatException>(() => codecs.Decode(OidVector, "-1"));
        Assert.Throws<OverflowException>(() => codecs.Decode(OidVector, "4294967296"));
        Assert.Throws<InvalidCastException>(() => codecs.Encode(Int2Vector, new[] { 1 }));
        Assert.Throws<InvalidCastException>(() => codecs.Encode(Int2Vector, new[] { "1" }));
        Assert.Throws<InvalidCastException>(() => codecs.Encode(OidVector, new int[] { 1 }));
    }

    [Fact]
    public async Task VectorArraysUseTheVectorElementCodec()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Equal(typeof(short[][]), codecs.GetFieldType(Int2VectorArray));
        var values = Assert.IsType<short[][]>(codecs.Decode(Int2VectorArray, "{\"1 2\",\"3\",NULL}"));
        Assert.Equal(new short[] { 1, 2 }, values[0]);
        Assert.Equal(new short[] { 3 }, values[1]);
        Assert.Null(values[2]);
        var text = codecs.Encode(Int2VectorArray, values);
        var again = Assert.IsType<short[][]>(codecs.Decode(Int2VectorArray, text));
        Assert.Equal(values, again);
    }
}
