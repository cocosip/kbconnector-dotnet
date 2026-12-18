using KingbaseConnector.Protocol;
using KingbaseConnector;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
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
            new(8006, 90, "pair", -1, 'c', 'C', 0, 0, 0, -1),
            new(8007, 90, "_pair", -1, 'b', 'A', 0, 8006, 0, -1)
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
    public async Task MalformedValuesAndUnknownInputAreRejected()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Throws<FormatException>(() => codecs.Decode(PgTextCodecs.RecordOid, "(1,2"));
        Assert.Throws<FormatException>(() => codecs.Decode(PgTextCodecs.RecordOid, "1,2)"));
        Assert.Throws<NotSupportedException>(() => codecs.Encode(PgTextCodecs.RecordOid, new[] { "x" }));
        Assert.Throws<InvalidCastException>(() => codecs.Encode(8006, "(1,x)"));
        Assert.Throws<InvalidCastException>(() => codecs.Encode(8006, new[] { 1 }));
    }

    [Fact]
    public async Task DeclaredCompositesRoundTripTheirFieldTexts()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Equal(typeof(string[]), codecs.GetFieldType(8006));
        Assert.Equal(new[] { "1", "x y", null }, Assert.IsType<string[]>(codecs.Decode(8006, "(1,\"x y\",)")));
        var fields = new[] { "1", "a b", null, "", "c\"d", "e\\f", "g,h" };
        var text = codecs.Encode(8006, fields);
        Assert.Equal("(\"1\",\"a b\",,\"\",\"c\"\"d\",\"e\\\\f\",\"g,h\")", text);
        Assert.Equal(fields, Assert.IsType<string[]>(codecs.Decode(8006, text)));
    }

    [Fact]
    public async Task DeclaredCompositeArraysRoundTripThroughTheirFieldArrays()
    {
        var codecs = new PgTextCodecs(await Catalog());
        Assert.Equal(typeof(string[][]), codecs.GetFieldType(8007));
        var values = new[] { new[] { "1", "a,b" }, new[] { "2", null } };
        var text = codecs.Encode(8007, values);
        Assert.Equal(new[] { "1", "a,b" }, values[0]);
        var decoded = Assert.IsType<string[][]>(codecs.Decode(8007, text));
        Assert.Equal(values, decoded);
    }

    [Fact]
    public async Task DeclaredCompositeMetadataExposesNamedProviderFieldsAndEncoding()
    {
        var catalog = await CompositeCatalog();
        var codecs = new PgTextCodecs(catalog);
        const uint pair = 8006, pairArray = 8007;
        Assert.Equal(typeof(string[]), codecs.GetFieldType(pair));
        Assert.Equal(typeof(KingbaseComposite), codecs.GetProviderSpecificFieldType(pair));
        Assert.Equal(typeof(string[]), codecs.GetProviderSpecificFieldType(PgTextCodecs.RecordOid));
        var text = "(42,\"a,b\",\"(7,x)\")";
        Assert.Equal(new[] { "42", "a,b", "(7,x)" }, Assert.IsType<string[]>(codecs.Decode(pair, text)));
        var composite = Assert.IsType<KingbaseComposite>(codecs.DecodeProviderSpecific(pair, text));
        Assert.Equal(3, composite.FieldCount);
        Assert.Equal(composite.Fields, composite.Fields);
        Assert.Equal("id", composite.Fields[0].Name);
        Assert.Equal("int4", composite.Fields[0].DataTypeName);
        Assert.Equal(8002u, composite.Fields[0].DataTypeOid);
        Assert.Equal("42", composite.Fields[0].Text);
        Assert.Equal(42, composite.Fields[0].Value);
        Assert.Equal(42, composite.GetFieldValue<int>(0));
        Assert.Equal("a,b", composite.GetFieldValue<string>("label"));
        Assert.True(composite.TryGetFieldValue<string>("label", out var labelValue));
        Assert.Equal("a,b", labelValue);
        Assert.IsType<KingbaseComposite>(composite.GetFieldValue<KingbaseComposite>(2));
        Assert.Equal("label", composite.Fields[1].Name);
        Assert.Equal("text", composite.Fields[1].DataTypeName);
        Assert.Equal("a,b", composite.Fields[1].Value);
        Assert.Equal("nested", composite.Fields[2].Name);
        Assert.Equal("nested", composite.Fields[2].DataTypeName);
        var nestedValue = Assert.IsType<KingbaseComposite>(composite.Fields[2].Value);
        Assert.Equal(2, nestedValue.FieldCount);
        Assert.Equal(7, nestedValue.Fields[0].Value);
        Assert.Equal("x", nestedValue.Fields[1].Value);
        Assert.Equal(composite, codecs.DecodeProviderSpecific(pair, text));
        Assert.Equal(composite, Assert.IsType<KingbaseComposite>(codecs.DecodeStreaming(pair, text, "ISO, MDY", "postgres", true)));
        var encoded = codecs.Encode(pair, composite);
        Assert.Equal("(\"42\",\"a,b\",\"(7,x)\")", encoded);
        Assert.Equal(composite, Assert.IsType<KingbaseComposite>(codecs.DecodeProviderSpecific(pair, encoded)));
        Assert.Equal(typeof(string[][]), codecs.GetFieldType(pairArray));
        Assert.Equal(typeof(KingbaseComposite[]), codecs.GetProviderSpecificFieldType(pairArray));
        var array = new[] { composite, null };
        var arrayText = codecs.Encode(pairArray, array);
        Assert.Contains("NULL", arrayText);
        Assert.IsType<string[][]>(codecs.Decode(pairArray, arrayText));
        var decodedArray = Assert.IsType<KingbaseComposite[]>(codecs.DecodeProviderSpecific(pairArray, arrayText));
        Assert.Equal(2, decodedArray.Length);
        Assert.Equal(composite, decodedArray[0]);
        Assert.Null(decodedArray[1]);
        Assert.Equal(decodedArray, Assert.IsType<KingbaseComposite[]>(codecs.DecodeStreaming(pairArray, arrayText, null, null, true)));
        var array2 = new KingbaseComposite?[,] { { composite, null }, { composite, composite } };
        var array2Text = codecs.Encode(pairArray, array2);
        var decoded2 = Assert.IsType<KingbaseComposite[,]>(codecs.DecodeProviderSpecific(pairArray, array2Text));
        Assert.Equal(composite, decoded2[0, 0]);
        Assert.Null(decoded2[0, 1]);
        Assert.Equal(composite, decoded2[1, 1]);
        using var reader = new KingbaseDataReader(
            [new PgTextResult([new("pair", 0, 0, pair, -1, -1)], [new string?[] { text }], "SELECT 1")], catalog);
        Assert.True(reader.Read());
        Assert.Equal(composite, reader.GetFieldValue<KingbaseComposite>(0));
        Assert.Equal(new[] { "42", "a,b", "(7,x)" }, Assert.IsType<string[]>(reader.GetValue(0)));
        using var arrayReader = new KingbaseDataReader(
            [new PgTextResult([new("pairs", 0, 0, pairArray, -1, -1)], [new string?[] { arrayText }], "SELECT 1")], catalog);
        Assert.True(arrayReader.Read());
        Assert.Equal(decodedArray, arrayReader.GetFieldValue<KingbaseComposite[]>(0));
        Assert.IsType<string[][]>(arrayReader.GetValue(0));
        var collection = new KingbaseParameterCollection();
        collection.Add(new KingbaseParameter("p", composite) { DataTypeName = "pg_catalog.pair" });
        try
        {
            var binding = PgParameterBindings.Create("SELECT :p", collection, catalog, KingbaseCompatibilityMode.PostgreSql, true);
            Assert.Equal(pair, Assert.Single(binding.Parameters).TypeOid);
        }
        finally { collection.Clear(); }
    }

    internal static async Task<PgTypeCatalog> CompositeCatalog()
    {
        var types = new[]
        {
            new PgTypeDescription(8000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
            new PgTypeDescription(8001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
            new PgTypeDescription(8002, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
            new PgTypeDescription(8003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
            new PgTypeDescription(8004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
            new PgTypeDescription(8005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1),
            new PgTypeDescription(PgTextCodecs.RecordOid, 90, "record", -1, 'p', 'P', 0, 0, 0, -1),
            new PgTypeDescription(8007, 90, "pair_array", -1, 'b', 'A', 0, 8006, 0, -1),
            new PgTypeDescription(8009, 90, "int4_array", -1, 'b', 'A', 0, 8002, 0, -1),
            new PgTypeDescription(8006, 90, "pair", -1, 'c', 'C', 0, 0, 0, -1, "pg_catalog", null, null,
                [new("id", 8002), new("label", 8004), new("nested", 8008)]),
            new PgTypeDescription(8008, 90, "nested", -1, 'c', 'C', 0, 0, 0, -1, "pg_catalog", null, null,
                [new("value", 8002), new("note", 8004)])
        };
        var rows = types.Select(type =>
        {
            var names = type.CompositeFields is { } fields ? "{" + string.Join(",", fields.Select(field => field.Name)) + "}" : null;
            var oids = type.CompositeFields is { } fieldOids ? "{" + string.Join(",", fieldOids.Select(field => field.TypeOid.ToString(System.Globalization.CultureInfo.InvariantCulture))) + "}" : null;
            return Row([
                type.Oid.ToString(System.Globalization.CultureInfo.InvariantCulture), type.NamespaceOid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                type.Namespace, type.Name, type.Size.ToString(System.Globalization.CultureInfo.InvariantCulture), type.Kind.ToString(), type.Category.ToString(),
                "t", type.BaseTypeOid.ToString(System.Globalization.CultureInfo.InvariantCulture), type.ElementTypeOid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                type.ArrayTypeOid.ToString(System.Globalization.CultureInfo.InvariantCulture), type.TypeModifier.ToString(System.Globalization.CultureInfo.InvariantCulture),
                null, names, oids]);
        });
        var response = Join(Description(15), Join(rows.ToArray()), Complete(), Ready());
        using var session = new PgQuerySession(new PgWire(new QueryStream(response)),
            new PgStartupResult(new Dictionary<string, string> { ["client_encoding"] = "UTF8" }, new PgBackendKey(1, 2)));
        Assert.True(KingbaseProductVersion.TryParse("KingbaseES V009R001C001B0001", out var version));
        return await PgTypeCatalog.LoadAsync(session, new PgIdentityResult(version!, "14", KingbaseCompatibilityMode.PostgreSql,
            KingbaseCompatibilityMode.PostgreSql, null, null));
    }
}
