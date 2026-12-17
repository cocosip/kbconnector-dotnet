using KingbaseConnector;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTextCodecsTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E136: provider-specific network values bind to inet/cidr/macaddr types without changing text outputs.</summary>
public sealed class NetworkValueTests
{
    const uint Inet = 8100, Cidr = 8101, MacAddr = 8102, MacAddr8 = 8103, InetDomain = 8110, MacDomain = 8111,
        InetArray = 8120, MacArray = 8121, MacArray8 = 8122;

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
            new(Inet, 90, "inet", -1, 'b', 'U', 0, 0, 0, -1),
            new(Cidr, 90, "cidr", -1, 'b', 'U', 0, 0, 0, -1),
            new(MacAddr, 90, "macaddr", 6, 'b', 'U', 0, 0, 0, -1),
            new(MacAddr8, 90, "macaddr8", 8, 'b', 'U', 0, 0, 0, -1),
            new(InetDomain, 100, "myinet", -1, 'd', 'U', Inet, 0, 0, -1, "public"),
            new(MacDomain, 100, "mymacaddr", 6, 'd', 'U', MacAddr, 0, 0, -1, "public"),
            new(InetArray, 90, "inet_array", -1, 'b', 'A', 0, Inet, 0, -1),
            new(MacArray, 90, "macaddr_array", -1, 'b', 'A', 0, MacAddr, 0, -1),
            new(MacArray8, 90, "macaddr8_array", -1, 'b', 'A', 0, MacAddr8, 0, -1)
        ];
        return await LoadCatalog(types);
    }

    [Fact]
    public void ConstructorsValidateAddressesAndMacBytes()
    {
        var inet = new KingbaseInet("192.168.1.5/24");
        Assert.Equal("192.168.1.5/24", inet.Text);
        Assert.Equal(24, new KingbaseInet(inet.Address, 24).PrefixLengthFromText());
        Assert.Throws<FormatException>(() => new KingbaseInet("300.1.1.1"));
        Assert.Throws<FormatException>(() => new KingbaseInet("192.168.1.5/33"));
        Assert.Throws<FormatException>(() => new KingbaseInet("192.168.1.5/"));
        Assert.Throws<ArgumentException>(() => new KingbaseInet(" "));
        var mac = new KingbaseMacAddress("08:00:2B:01:02:03");
        Assert.Equal("08:00:2b:01:02:03", mac.Text);
        Assert.Equal(6, mac.Bytes.Length);
        Assert.False(mac.IsEightByte);
        Assert.True(new KingbaseMacAddress("08:00:2b:01:02:03:04:05").IsEightByte);
        foreach (var alternative in new[]
        {
            "08-00-2B-01-02-03", "08002b:010203", "08002b-010203", "0800.2b01.0203", "0800-2b01-0203", "08002b010203"
        })
        {
            var parsed = new KingbaseMacAddress(alternative);
            Assert.Equal("08:00:2b:01:02:03", parsed.Text);
            Assert.Equal(mac.Bytes, parsed.Bytes);
            Assert.False(parsed.IsEightByte);
        }
        foreach (var alternative in new[] { "08-00-2b-01-02-03-04-05", "08002b0102030405", "0800.2b01.0203.0405" })
        {
            var parsed = new KingbaseMacAddress(alternative);
            Assert.Equal("08:00:2b:01:02:03:04:05", parsed.Text);
            Assert.True(parsed.IsEightByte);
        }
        Assert.Throws<FormatException>(() => new KingbaseMacAddress("08:00:2b:01:02"));
        Assert.Throws<FormatException>(() => new KingbaseMacAddress("08:00:2b:01:02:zz"));
        Assert.Throws<FormatException>(() => new KingbaseMacAddress("08:00-2b:01:02:03"));
        Assert.Throws<FormatException>(() => new KingbaseMacAddress("0800.2b.01.02.03"));
        Assert.Throws<FormatException>(() => new KingbaseMacAddress("08002b01020304"));
    }

    [Fact]
    public async Task ValuesInferProviderTypesAndEncodeToServerText()
    {
        var catalog = await Catalog();
        var codecs = new PgTextCodecs(catalog);
        var inet = new KingbaseInet("192.168.1.5/24");
        var mac = new KingbaseMacAddress("08:00:2b:01:02:03");
        Assert.Equal("192.168.1.5/24", codecs.Encode(Inet, inet));
        Assert.Equal("08:00:2b:01:02:03", codecs.Encode(MacAddr, mac));
        var binding = PgParameterBindings.Create("SELECT :i, :m", new KingbaseParameterCollection
        {
            new KingbaseParameter("i", inet), new KingbaseParameter("m", mac)
        }, catalog, KingbaseCompatibilityMode.PostgreSql, true);
        Assert.Equal(Inet, binding.Parameters[0].TypeOid);
        Assert.Equal(MacAddr, binding.Parameters[1].TypeOid);
        var cidr = new KingbaseParameter("c", new KingbaseInet("192.168.1.0/24")) { KingbaseDbType = KingbaseDbType.Cidr };
        var explicitBinding = PgParameterBindings.Create("SELECT :c", new KingbaseParameterCollection { cidr }, catalog, KingbaseCompatibilityMode.PostgreSql, true);
        Assert.Equal(Cidr, explicitBinding.Parameters[0].TypeOid);
        Assert.Equal("192.168.1.0/24", codecs.Encode(Cidr, cidr.Value!));
        var wrong = new KingbaseParameter("m", mac) { KingbaseDbType = KingbaseDbType.Inet };
        Assert.Throws<InvalidCastException>(() => codecs.Encode(Inet, mac));
    }

    [Fact]
    public async Task ProviderSpecificGettersExposeNetworkValuesWhileDefaultValuesStayText()
    {
        var catalog = await Catalog();
        PgColumnDescription[] columns =
        [
            new("i", 0, 0, Inet, -1, -1),
            new("c", 0, 0, Cidr, -1, -1),
            new("m", 0, 0, MacAddr, 6, -1),
            new("n", 0, 0, MacAddr8, 8, -1)
        ];
        var rows = new[]
        {
            new string?[] { "192.168.1.5/24", "192.168.1.0/24", "08:00:2b:01:02:03", "08:00:2b:01:02:03:04:05" },
            new string?[] { null, null, null, null }
        };
        using var reader = new KingbaseDataReader(new[] { new PgTextResult(columns, rows, "SELECT 2", "ISO, MDY") }, catalog);
        Assert.True(reader.Read());
        Assert.All(Enumerable.Range(0, 4), index => Assert.Equal(typeof(string), reader.GetFieldType(index)));
        Assert.Equal("192.168.1.5/24", reader.GetValue(0));
        Assert.Equal(typeof(KingbaseInet), reader.GetProviderSpecificFieldType(0));
        Assert.Equal(typeof(KingbaseInet), reader.GetProviderSpecificFieldType(1));
        Assert.Equal(typeof(KingbaseMacAddress), reader.GetProviderSpecificFieldType(2));
        Assert.Equal(typeof(KingbaseMacAddress), reader.GetProviderSpecificFieldType(3));
        Assert.Equal("192.168.1.5/24", Assert.IsType<KingbaseInet>(reader.GetProviderSpecificValue(0)).Text);
        Assert.Equal("192.168.1.0/24", reader.GetFieldValue<KingbaseInet>(1).Text);
        Assert.Equal("08:00:2b:01:02:03", Assert.IsType<KingbaseMacAddress>(reader.GetProviderSpecificValue(2)).Text);
        Assert.Equal("08:00:2b:01:02:03:04:05", reader.GetFieldValue<KingbaseMacAddress>(3).Text);
        Assert.Equal("192.168.1.5/24", reader.GetFieldValue<string>(0));
        var values = new object[4];
        Assert.Equal(4, reader.GetProviderSpecificValues(values));
        Assert.IsType<KingbaseInet>(values[0]);
        Assert.IsType<KingbaseInet>(values[1]);
        Assert.IsType<KingbaseMacAddress>(values[2]);
        Assert.IsType<KingbaseMacAddress>(values[3]);
        Assert.True(reader.Read());
        Assert.Equal(DBNull.Value, reader.GetProviderSpecificValue(0));
        Assert.Equal(DBNull.Value, reader.GetProviderSpecificValue(2));
        Assert.False(reader.Read());

        var codecs = new PgTextCodecs(catalog);
        Assert.IsType<KingbaseInet>(codecs.DecodeStreaming(Inet, "192.168.1.5/24", null, null, provider: true));
        Assert.Equal("192.168.1.5/24", codecs.DecodeStreaming(Inet, "192.168.1.5/24", null, null, provider: false));
        Assert.IsType<KingbaseMacAddress>(codecs.DecodeStreaming(MacAddr8, "08:00:2b:01:02:03:04:05", null, null, provider: true));
        Assert.Throws<FormatException>(() => codecs.DecodeProviderSpecific(MacAddr, "08-00-2b-01-02-zz"));
    }

    [Fact]
    public async Task NetworkDomainsAcceptProviderInputAndExposeProviderSpecificResults()
    {
        var catalog = await Catalog();
        var codecs = new PgTextCodecs(catalog);
        var inet = new KingbaseInet("192.168.1.5/24");
        var mac = new KingbaseMacAddress("08:00:2b:01:02:03");
        Assert.Equal("192.168.1.5/24", codecs.Encode(InetDomain, inet));
        Assert.Equal("08:00:2b:01:02:03", codecs.Encode(MacDomain, mac));
        Assert.Equal("192.168.1.5/24", codecs.Decode(InetDomain, "192.168.1.5/24"));
        Assert.IsType<KingbaseInet>(codecs.DecodeProviderSpecific(InetDomain, "192.168.1.5/24"));
        Assert.IsType<KingbaseMacAddress>(codecs.DecodeProviderSpecific(MacDomain, "08:00:2b:01:02:03"));
        Assert.Equal(typeof(string), codecs.GetFieldType(InetDomain));
        Assert.Equal(typeof(KingbaseInet), codecs.GetProviderSpecificFieldType(InetDomain));
        Assert.Equal(typeof(KingbaseMacAddress), codecs.GetProviderSpecificFieldType(MacDomain));
        Assert.Throws<InvalidCastException>(() => codecs.Encode(InetDomain, mac));
        var binding = PgParameterBindings.Create("SELECT :i, :m", new KingbaseParameterCollection
        {
            new KingbaseParameter("i", inet) { DataTypeName = "public.myinet" },
            new KingbaseParameter("m", mac) { DataTypeName = "public.mymacaddr" }
        }, catalog, KingbaseCompatibilityMode.PostgreSql, true);
        Assert.Equal(InetDomain, binding.Parameters[0].TypeOid);
        Assert.Equal(MacDomain, binding.Parameters[1].TypeOid);
        Assert.Equal(inet, binding.Parameters[0].Value);
        Assert.Equal(mac, binding.Parameters[1].Value);
    }

    [Fact]
    public async Task NetworkArraysExposeProviderSpecificValuesAndAcceptProviderInputs()
    {
        var catalog = await Catalog();
        var codecs = new PgTextCodecs(catalog);
        Assert.Equal(typeof(string[]), codecs.GetFieldType(InetArray));
        Assert.Equal(typeof(KingbaseInet?[]), codecs.GetProviderSpecificFieldType(InetArray));
        Assert.Equal(typeof(KingbaseMacAddress?[]), codecs.GetProviderSpecificFieldType(MacArray));
        var inetArray = new KingbaseInet?[] { new("192.168.1.5/24"), null, new("2001:db8::1/64") };
        var encoded = codecs.Encode(InetArray, inetArray);
        Assert.Equal("{\"192.168.1.5/24\",NULL,\"2001:db8::1/64\"}", encoded);
        Assert.Equal(new string?[] { "192.168.1.5/24", null, "2001:db8::1/64" }, codecs.Decode(InetArray, encoded));
        var decoded = Assert.IsType<KingbaseInet?[]>(codecs.DecodeProviderSpecific(InetArray, encoded));
        Assert.Equal(inetArray, decoded);
        Assert.Equal(inetArray, Assert.IsType<KingbaseInet?[]>(codecs.DecodeStreaming(InetArray, encoded, null, null, true)));
        var macArray = new KingbaseMacAddress?[] { new("08:00:2b:01:02:03"), null, new("08:00:2b:01:02:03:04:05") };
        var macEncoded = codecs.Encode(MacArray, macArray);
        Assert.Equal(macArray, Assert.IsType<KingbaseMacAddress?[]>(codecs.DecodeProviderSpecific(MacArray, macEncoded)));
        Assert.Equal(macArray, Assert.IsType<KingbaseMacAddress?[]>(codecs.DecodeStreaming(MacArray, macEncoded, null, null, true)));
        using var reader = new KingbaseDataReader(
            [new PgTextResult([new("inet", 0, 0, InetArray, -1, -1)], [new string?[] { encoded }], "SELECT 1")], catalog);
        Assert.True(reader.Read());
        Assert.Equal(inetArray, reader.GetFieldValue<KingbaseInet?[]>(0));
        Assert.Equal(inetArray, Assert.IsType<KingbaseInet?[]>(reader.GetProviderSpecificValue(0)));
        Assert.Equal(new string?[] { "192.168.1.5/24", null, "2001:db8::1/64" }, reader.GetFieldValue<string[]>(0));
        var collection = new KingbaseParameterCollection();
        collection.Add(new KingbaseParameter("p", inetArray) { DataTypeName = "pg_catalog.inet_array" });
        try
        {
            var binding = PgParameterBindings.Create("SELECT :p", collection, catalog, KingbaseCompatibilityMode.PostgreSql, true);
            var parameter = Assert.Single(binding.Parameters);
            Assert.Equal(InetArray, parameter.TypeOid);
            Assert.Equal(inetArray, Assert.IsType<KingbaseInet?[]>(parameter.Value));
        }
        finally { collection.Clear(); }
        var inferredCollection = new KingbaseParameterCollection();
        inferredCollection.Add(new KingbaseParameter("i", inetArray));
        inferredCollection.Add(new KingbaseParameter("m", new KingbaseMacAddress?[] { null, new("08:00:2b:01:02:03:04:05") }));
        try
        {
            var inferred = PgParameterBindings.Create("SELECT :i, :m", inferredCollection, catalog, KingbaseCompatibilityMode.PostgreSql, true);
            Assert.Equal(InetArray, inferred.Parameters[0].TypeOid);
            Assert.Equal(MacArray8, inferred.Parameters[1].TypeOid);
        }
        finally { inferredCollection.Clear(); }
    }

    [Fact]
    public async Task BinaryCopyNetworkSelectorsUseVerifiedBinaryLayouts()
    {
        var catalog = await Catalog();
        Assert.Equal(new[] { "inet", "cidr", "macaddr", "macaddr8" },
            PgBinaryCopyCodec.Resolve(catalog, [KingbaseDbType.Inet, KingbaseDbType.Cidr, KingbaseDbType.MacAddr, KingbaseDbType.MacAddr8]));
        var inet = new KingbaseInet("192.168.1.5/24");
        Assert.Equal(new byte[] { 2, 24, 0, 4, 192, 168, 1, 5 }, PgBinaryCopyCodec.Encode("inet", inet, 1048576));
        Assert.Equal("192.168.1.5/24", Assert.IsType<KingbaseInet>(PgBinaryCopyCodec.Decode("inet", [2, 24, 0, 4, 192, 168, 1, 5])).Text);
        Assert.Equal("192.168.1.5", Assert.IsType<KingbaseInet>(PgBinaryCopyCodec.Decode("inet", [2, 32, 0, 4, 192, 168, 1, 5])).Text);
        var cidr = new KingbaseInet("192.168.1.0/24");
        Assert.Equal(new byte[] { 2, 24, 1, 4, 192, 168, 1, 0 }, PgBinaryCopyCodec.Encode("cidr", cidr, 1048576));
        Assert.Equal("192.168.1.0/24", Assert.IsType<KingbaseInet>(PgBinaryCopyCodec.Decode("cidr", [2, 24, 1, 4, 192, 168, 1, 0])).Text);
        var v6 = new KingbaseInet("2001:db8::1/64");
        var v6Bytes = System.Net.IPAddress.Parse("2001:db8::1").GetAddressBytes();
        var expectedV6 = new byte[4 + v6Bytes.Length];
        expectedV6[0] = 3; expectedV6[1] = 64; expectedV6[2] = 0; expectedV6[3] = (byte)v6Bytes.Length;
        Buffer.BlockCopy(v6Bytes, 0, expectedV6, 4, v6Bytes.Length);
        Assert.Equal(expectedV6, PgBinaryCopyCodec.Encode("inet", v6, 1048576));
        Assert.Equal("2001:db8::1/64", Assert.IsType<KingbaseInet>(PgBinaryCopyCodec.Decode("inet", expectedV6)).Text);
        var mac6 = new KingbaseMacAddress("08:00:2b:01:02:03");
        var mac8 = new KingbaseMacAddress("08:00:2b:01:02:03:04:05");
        Assert.Equal(new byte[] { 8, 0, 0x2b, 1, 2, 3 }, PgBinaryCopyCodec.Encode("macaddr", mac6, 1048576));
        Assert.Equal(mac6, PgBinaryCopyCodec.Decode("macaddr", [8, 0, 0x2b, 1, 2, 3]));
        Assert.Equal(new byte[] { 8, 0, 0x2b, 1, 2, 3, 4, 5 }, PgBinaryCopyCodec.Encode("macaddr8", mac8, 1048576));
        Assert.Equal(mac8, PgBinaryCopyCodec.Decode("macaddr8", [8, 0, 0x2b, 1, 2, 3, 4, 5]));
        Assert.Null(PgBinaryCopyCodec.Encode("inet", null, 1048576));
        Assert.Null(PgBinaryCopyCodec.Encode("macaddr8", DBNull.Value, 1048576));
        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode("inet", mac6, 1048576));
        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode("macaddr", mac8, 1048576));
        Assert.Throws<ArgumentException>(() => PgBinaryCopyCodec.Encode("macaddr", mac6, 5));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("inet", [2, 24, 0, 4, 192, 168, 1]));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("inet", [9, 32, 0, 4, 1, 2, 3, 4]));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("macaddr", [1, 2, 3]));
    }
}

internal static class NetworkTestExtensions
{
    internal static int PrefixLengthFromText(this KingbaseInet value) =>
        int.Parse(value.Text.Substring(value.Text.IndexOf('/') + 1), System.Globalization.CultureInfo.InvariantCulture);
}
