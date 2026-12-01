using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTextCodecsTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E101: an anonymous record exposes its field texts.</summary>
public sealed class RecordCodecTests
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
            new(PgTextCodecs.RecordOid, 90, "record", -1, 'p', 'P', 0, 0, 0, -1),
            new(8006, 90, "pair", -1, 'c', 'C', 0, 0, 0, -1)
        ];
        return await LoadCatalog(types);
    }

    [Fact]
    public async Task FieldsDecodeToTheirTextWithNullsAndQuoting()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Equal(typeof(string[]), codecs.GetFieldType(PgTextCodecs.RecordOid));
        Assert.Equal(new[] { "1", "a b", null }, Assert.IsType<string[]>(codecs.Decode(PgTextCodecs.RecordOid, "(1,\"a b\",)")));
        Assert.Equal(new[] { "a,b", "c\"d" }, Assert.IsType<string[]>(codecs.Decode(PgTextCodecs.RecordOid, "(\"a,b\",\"c\"\"d\")")));
        Assert.Equal(new[] { "(1,2)" }, Assert.IsType<string[]>(codecs.Decode(PgTextCodecs.RecordOid, "(\"(1,2)\")")));
        Assert.Empty(Assert.IsType<string[]>(codecs.Decode(PgTextCodecs.RecordOid, "()")));
    }

    [Fact]
    public async Task MalformedValuesAndEncodingAreRejected()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Throws<FormatException>(() => codecs.Decode(PgTextCodecs.RecordOid, "(1,2"));
        Assert.Throws<FormatException>(() => codecs.Decode(PgTextCodecs.RecordOid, "1,2)"));
        Assert.Throws<NotSupportedException>(() => codecs.Encode(PgTextCodecs.RecordOid, new[] { "x" }));
    }

    [Fact]
    public async Task DeclaredCompositesExposeTheirFieldTextsAndStayReadOnly()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Equal(typeof(string[]), codecs.GetFieldType(8006));
        Assert.Equal(new[] { "1", "x y", null }, Assert.IsType<string[]>(codecs.Decode(8006, "(1,\"x y\",)")));
        Assert.Throws<NotSupportedException>(() => codecs.Encode(8006, new[] { "x" }));
    }}


