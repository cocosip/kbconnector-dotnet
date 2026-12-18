using KingbaseConnector;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PgTextCodecsTests;

namespace KingbaseConnector.ProtocolTests;

public sealed class MultirangeCodecTests
{
    static async Task<PgTypeCatalog> Catalog() => await LoadCatalog(new[]
    {
        new PgTypeDescription(8000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
        new PgTypeDescription(8001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
        new PgTypeDescription(8002, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
        new PgTypeDescription(8003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
        new PgTypeDescription(8004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
        new PgTypeDescription(8005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1),
        new PgTypeDescription(8006, 90, "int4range", -1, 'r', 'R', 0, 0, 0, -1),
        new PgTypeDescription(8010, 90, "int4multirange", -1, 'm', 'R', 0, 0, 0, -1)
    });

    static async Task<PgTypeCatalog> BinaryCatalog()
    {
        var types = new[]
        {
            new PgTypeDescription(8000, 90, "bool", 1, 'b', 'B', 0, 0, 0, -1),
            new PgTypeDescription(8001, 90, "int2", 2, 'b', 'N', 0, 0, 0, -1),
            new PgTypeDescription(8002, 90, "int4", 4, 'b', 'N', 0, 0, 0, -1),
            new PgTypeDescription(8003, 90, "int8", 8, 'b', 'N', 0, 0, 0, -1),
            new PgTypeDescription(8004, 90, "text", -1, 'b', 'S', 0, 0, 0, -1),
            new PgTypeDescription(8005, 90, "bytea", -1, 'b', 'U', 0, 0, 0, -1),
            new PgTypeDescription(8006, 90, "int4range", -1, 'r', 'R', 0, 0, 0, -1),
            new PgTypeDescription(8010, 90, "int4multirange", -1, 'm', 'R', 0, 0, 0, -1)
        };
        var rows = types.Select(type => Row([
            type.Oid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            type.NamespaceOid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            type.Namespace, type.Name, type.Size.ToString(System.Globalization.CultureInfo.InvariantCulture), type.Kind.ToString(), type.Category.ToString(),
            "t", type.BaseTypeOid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            type.ElementTypeOid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            type.ArrayTypeOid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            type.TypeModifier.ToString(System.Globalization.CultureInfo.InvariantCulture), null, null, null,
            type.Name == "int4range" ? "8002" : null]));
        var response = Join(Description(16), Join(rows.ToArray()), Complete(), Ready());
        using var session = new PgQuerySession(new PgWire(new QueryStream(response)),
            new PgStartupResult(new Dictionary<string, string> { ["client_encoding"] = "UTF8" }, new PgBackendKey(1, 2)));
        Assert.True(KingbaseProductVersion.TryParse("KingbaseES V009R001C001B0001", out var version));
        return await PgTypeCatalog.LoadAsync(session, new PgIdentityResult(version!, "14", KingbaseCompatibilityMode.PostgreSql,
            KingbaseCompatibilityMode.PostgreSql, null, null));
    }

    [Fact]
    public async Task MultirangeTextRoundTripsAndInfersTypedParameter()
    {
        var catalog = await Catalog();
        var codecs = new PgTextCodecs(catalog);
        var text = "{[1,5),[7,10)}";
        var value = Assert.IsType<KingbaseMultirange>(codecs.Decode(8010, text));
        Assert.Equal(2, value.Count);
        Assert.Equal("1", value.Ranges[0].Lower);
        Assert.Equal("{[1,5),[7,10)}", value.ToString());
        Assert.Equal(text, codecs.Encode(8010, value));
        Assert.Equal(typeof(KingbaseMultirange), codecs.GetFieldType(8010));
        Assert.Equal(typeof(KingbaseMultirange), codecs.GetProviderSpecificFieldType(8010));
        Assert.True(KingbaseMultirange.TryParse("{}", out var empty));
        Assert.True(empty.IsEmpty);
        Assert.False(KingbaseMultirange.TryParse("{[1,5)", out _));
        var typed = new KingbaseMultirange(new[] { new KingbaseRange("1", "5", true, false).WithTypedBounds(1, 5) });
        var binding = PgParameterBindings.Create("SELECT :m", new KingbaseParameterCollection
        {
            new KingbaseParameter("m", typed)
        }, catalog, KingbaseCompatibilityMode.PostgreSql, true);
        var bound = Assert.Single(binding.Parameters);
        Assert.Equal(8010u, bound.TypeOid);
        Assert.Equal("{[1,5)}", Assert.IsType<KingbaseMultirange>(bound.Value).ToString());
    }

    [Fact]
    public async Task MultirangeBinaryCopyAndResultRoundTrip()
    {
        var catalog = await BinaryCatalog();
        var value = new KingbaseMultirange(new[]
        {
            new KingbaseRange("1", "5", true, false),
            new KingbaseRange("7", "10", true, false)
        });
        var encoded = PgBinaryCopyTypeCodec.Encode(catalog, 8010, value, PgBinaryCopyCodec.MaxRowBytes) ??
            throw new InvalidOperationException("Multirange encoding returned null.");
        Assert.Equal(value, Assert.IsType<KingbaseMultirange>(PgBinaryCopyTypeCodec.Decode(catalog, 8010, encoded)));
        Assert.Equal("{[\"1\",\"5\"),[\"7\",\"10\")}", PgBinaryResultCodecs.ToText(catalog, 8010, encoded, "ISO, MDY", "postgres"));
        Assert.True(PgBinaryResultCodecs.Supports(catalog, 8010, "ISO, MDY", "postgres"));
        Assert.True(KingbaseMultirange.TryParse("{[1,5),empty,[7,10)}", out var withEmpty));
        Assert.Equal(3, withEmpty.Count);
        Assert.True(withEmpty.Ranges[1].IsEmpty);
    }
}
