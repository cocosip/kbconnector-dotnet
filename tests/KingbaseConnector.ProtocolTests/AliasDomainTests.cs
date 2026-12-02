using System.Globalization;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.NativeScalarTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E117: a mode-native alias domain adopts the codec of the base scalar behind it.</summary>
public sealed class AliasDomainTests
{
    // The fixture base rows give int4 OID 10002, text 10004 and bytea 10005.
    const uint Int4 = 10002, Text = 10004, Bytea = 10005;

    static List<string?[]> BaseTypes() => [.. BaseRows(),
        DynamicRow(1100, "90", "pg_catalog", "timestamp", "8", 'b', 'D'),
        DynamicRow(1101, "90", "pg_catalog", "jsonb", "-1", 'b', 'U'),
        DynamicRow(8013, "91", "sys", "blob", "-1", 'd', 'U', (int)Bytea),
        DynamicRow(5041, "91", "sys", "nvarchar", "-1", 'b', 'S'),
        DynamicRow(8020, "91", "sys", "date", "8", 'd', 'D', 1100)];

    [Fact]
    public async Task IntAliasesDecodeAndBindThroughInt4()
    {
        var catalog = await Load(KingbaseCompatibilityMode.MySql, nativeRows:
        [
            NativeRow(20000, "mediumint", "4", 'N', "pg_catalog.domain_in", "pg_catalog.int4out", (int)Int4),
            NativeRow(20001, "int1", "4", 'N', "pg_catalog.domain_in", "pg_catalog.int4out", (int)Int4)
        ], baseRows: BaseTypes());
        var codecs = new PgTextCodecs(catalog);
        foreach (var name in new[] { "sys.mediumint", "sys.int1" })
        {
            var oid = catalog.ByName[name].Oid;
            Assert.Equal(typeof(int), codecs.GetFieldType(oid));
            Assert.Equal(42, codecs.Decode(oid, "42"));
            Assert.Equal("42", codecs.Encode(oid, 42));
        }
        var binding = PgParameterBindings.Create("SELECT :p", new KingbaseParameterCollection
        {
            new KingbaseParameter("p", 7) { DataTypeName = "sys.mediumint" }
        }, catalog, KingbaseCompatibilityMode.MySql, true);
        Assert.Equal(catalog.ByName["sys.mediumint"].Oid, binding.Parameters[0].TypeOid);
    }

    [Fact]
    public async Task StringBlobAndJsonAliasesAdoptTheirBaseLayout()
    {
        var catalog = await Load(KingbaseCompatibilityMode.MySql, nativeRows:
        [
            NativeRow(8013, "blob", "-1", 'U', "pg_catalog.byteain", "pg_catalog.blobout", (int)Bytea),
            NativeRow(20001, "longblob", "-1", 'U', "pg_catalog.domain_in", "pg_catalog.blobout", 8013),
            NativeRow(20002, "longtext", "-1", 'S', "pg_catalog.domain_in", "pg_catalog.textout", (int)Text),
            NativeRow(20003, "json", "-1", 'U', "pg_catalog.domain_in", "pg_catalog.jsonb_out", 1101)
        ], baseRows: BaseTypes());
        var codecs = new PgTextCodecs(catalog);
        var blob = catalog.ByName["sys.longblob"];
        Assert.Equal("bytea", blob.CodecName);
        Assert.Equal(new byte[] { 0x41, 0x42 }, codecs.Decode(blob.Oid, "\\x4142"));
        Assert.Equal("long text", codecs.Decode(catalog.ByName["sys.longtext"].Oid, "long text"));
        Assert.Equal("{\"a\": 1}", codecs.Decode(catalog.ByName["sys.json"].Oid, "{\"a\": 1}"));
    }

    [Fact]
    public async Task OraDateAndSysnameKeepTheirModeCalendarAndText()
    {
        var oracle = await Load(KingbaseCompatibilityMode.Oracle, nativeRows:
        [
            NativeRow(8020, "date", "8", 'D', "pg_catalog.ora_date_in", "sys.ora_date_out", 1100),
            NativeRow(20001, "ora_date", "8", 'D', "pg_catalog.domain_in", "sys.ora_date_out", 8020)
        ], baseRows: BaseTypes());
        var oracleCodecs = new PgTextCodecs(oracle);
        Assert.Equal("oracle_date", oracle.ByName["sys.ora_date"].CodecName);
        Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 9), oracleCodecs.Decode(oracle.ByName["sys.ora_date"].Oid, "2024-05-06 07:08:09", "ISO, MDY"));

        var sqlServer = await Load(KingbaseCompatibilityMode.SqlServer, nativeRows:
        [
            NativeRow(5041, "nvarchar", "-1", 'S', "sys.nvarchar_in", "sys.nvarchar_out", kind: 'b'),
            NativeRow(20001, "sysname", "-1", 'S', "pg_catalog.domain_in", "sys.nvarchar_out", 5041)
        ], baseRows: BaseTypes());
        Assert.Equal(typeof(string), new PgTextCodecs(sqlServer).GetFieldType(sqlServer.ByName["sys.sysname"].Oid));
    }

    // A domain whose IO functions are not exactly its base's keeps the text path, so Oracle-style date aliases and
    // any unproven row stay readable as text instead of being misparsed.
    [Fact]
    public async Task UnprovenAliasDomainsKeepTheTextPath()
    {
        // The base catalog reports these rows as placeholders first, so the unproven native rows leave those entries.
        var bases = BaseTypes();
        bases.Add(DynamicRow(20000, "91", "sys", "simple_integer", "4", 'd', 'N', (int)Int4));
        bases.Add(DynamicRow(20001, "91", "sys", "natural", "4", 'd', 'N', (int)Int4));
        bases.Add(DynamicRow(20002, "91", "sys", "positiven", "8", 'd', 'N', (int)Int4));
        bases.Add(DynamicRow(20003, "91", "sys", "ora_date", "8", 'd', 'D', 8020));
        var catalog = await Load(KingbaseCompatibilityMode.Oracle, nativeRows:
        [
            NativeRow(20000, "simple_integer", "4", 'N', "pg_catalog.int4in", "pg_catalog.int4out", (int)Int4),
            NativeRow(20001, "natural", "4", 'N', "pg_catalog.domain_in", "pg_catalog.varcharout", (int)Int4),
            NativeRow(20002, "positiven", "8", 'N', "pg_catalog.domain_in", "pg_catalog.int4out", (int)Int4),
            NativeRow(20003, "ora_date", "8", 'D', "pg_catalog.domain_in", "sys.ora_date_out", 8020)
        ], baseRows: bases);
        foreach (var name in new[] { "sys.simple_integer", "sys.natural", "sys.positiven" })
        {
            var type = catalog.ByName[name];
            Assert.Equal(PgTextCodecs.PlaceholderText, type.CodecName);
            Assert.Equal(typeof(string), new PgTextCodecs(catalog).GetFieldType(type.Oid));
        }
    }
}
