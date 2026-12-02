using System.Data;
using System.Globalization;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.NativeScalarTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E118: SQL Server's native uniqueidentifier is a GUID through the uuid codec and COPY layout.</summary>
public sealed class SqlServerUniqueIdentifierTests
{
    static readonly Guid Value = Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff");

    static Task<PgTypeCatalog> Catalog() => Load(KingbaseCompatibilityMode.SqlServer, nativeRows:
    [
        // The supplied server reports this type through C-language IO, so the row carries a false internal-language flag.
        NativeRow(20000, "uniqueidentifier", "16", 'U', "sys.uniqueidentifier_in", "sys.uniqueidentifier_out", kind: 'b', internalIo: false)
    ]);

    [Fact]
    public async Task TextAndCopyPathsExposeTheGuid()
    {
        var catalog = await Catalog();
        var oid = catalog.ByName["sys.uniqueidentifier"].Oid;
        var codecs = new PgTextCodecs(catalog);
        Assert.Equal(typeof(Guid), codecs.GetFieldType(oid));
        Assert.Equal(Value, codecs.Decode(oid, "6F9619FF-8B86-D011-B42D-00C04FC964FF"));
        Assert.Equal("6f9619ff-8b86-d011-b42d-00c04fc964ff", codecs.Encode(oid, Value));
        Assert.Equal(["uuid"], PgBinaryCopyCodec.Resolve(catalog, [KingbaseDbType.SqlServerUniqueIdentifier]));
        var bytes = PgBinaryCopyCodec.Encode("uuid", Value, 16)!;
        Assert.Equal(16, bytes.Length);
        Assert.Equal(Value, PgBinaryCopyCodec.Decode("uuid", bytes));
        // A bare Guid still infers the PG uuid selector; the native identity is chosen explicitly.
        Assert.Equal(KingbaseDbType.Uuid, KingbaseParameterTypes.Infer(Value));
        Assert.Equal(DbType.Guid, KingbaseParameterTypes.ToDbType(KingbaseDbType.SqlServerUniqueIdentifier));
    }

    [Fact]
    public async Task ParameterBindsTheNativeIdentity()
    {
        var catalog = await Catalog();
        var binding = PgParameterBindings.Create("SELECT :p", new KingbaseParameterCollection
        {
            new KingbaseParameter("p", Value) { DataTypeName = "sys.uniqueidentifier" }
        }, catalog, KingbaseCompatibilityMode.SqlServer, true);
        Assert.Equal(catalog.ByName["sys.uniqueidentifier"].Oid, binding.Parameters[0].TypeOid);
        Assert.Equal(Value, binding.Parameters[0].Value);
    }

    // Every other native spec still requires both IO functions in the internal language.
    [Fact]
    public async Task OtherNativeSpecsStillRequireInternalIo()
    {
        var bases = BaseRows();
        bases.Add(DynamicRow(20000, "91", "sys", "mediumint", "4", 'd', 'N', 10002));
        var catalog = await Load(KingbaseCompatibilityMode.MySql, nativeRows:
        [
            NativeRow(20000, "mediumint", "4", 'N', "pg_catalog.domain_in", "pg_catalog.int4out", 10002, internalIo: false)
        ], baseRows: bases);
        Assert.Equal(PgTextCodecs.PlaceholderText, catalog.ByName["sys.mediumint"].CodecName);
        Assert.Equal(typeof(string), new PgTextCodecs(catalog).GetFieldType(catalog.ByName["sys.mediumint"].Oid));
    }
}
