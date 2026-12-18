using KingbaseConnector;
using KingbaseConnector.Protocol;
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
}
