using KingbaseConnector;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTextCodecsTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E139: a KingbaseCursor binds as a refcursor input through its server name.</summary>
public sealed class CursorBindingTests
{
    const uint RefCursor = 8200;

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
            new(RefCursor, 90, "refcursor", -1, 'b', 'U', 0, 0, 0, -1)
        ];
        return await LoadCatalog(types);
    }

    [Fact]
    public async Task CursorBindsAsRefCursorAndEncodesItsName()
    {
        var catalog = await Catalog();
        var codecs = new PgTextCodecs(catalog);
        var cursor = new KingbaseCursor(null!, null!, 0, "cur\"1", null);
        var binding = PgParameterBindings.Create("SELECT :c", new KingbaseParameterCollection
        {
            new KingbaseParameter("c", cursor)
        }, catalog, KingbaseCompatibilityMode.PostgreSql, true);
        Assert.Equal(RefCursor, binding.Parameters[0].TypeOid);
        Assert.Equal("cur\"1", codecs.Encode(RefCursor, cursor));
        Assert.Throws<InvalidCastException>(() => codecs.Encode(8004, cursor));
    }

    [Fact]
    public async Task ExplicitRefCursorTypeNameAcceptsTheCursorValue()
    {
        var catalog = await Catalog();
        var codecs = new PgTextCodecs(catalog);
        var cursor = new KingbaseCursor(null!, null!, 0, "fetch_one", null);
        var parameter = new KingbaseParameter("c", cursor) { DataTypeName = "refcursor" };
        var binding = PgParameterBindings.Create("SELECT :c", new KingbaseParameterCollection { parameter },
            catalog, KingbaseCompatibilityMode.PostgreSql, true);
        Assert.Equal(RefCursor, binding.Parameters[0].TypeOid);
        Assert.Equal("fetch_one", codecs.Encode(RefCursor, parameter.Value!));
    }
}
