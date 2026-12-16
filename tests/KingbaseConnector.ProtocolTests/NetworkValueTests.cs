using KingbaseConnector;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTextCodecsTests;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E136: provider-specific network values bind to inet/cidr/macaddr types without changing text outputs.</summary>
public sealed class NetworkValueTests
{
    const uint Inet = 8100, Cidr = 8101, MacAddr = 8102, MacAddr8 = 8103;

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
            new(MacAddr8, 90, "macaddr8", 8, 'b', 'U', 0, 0, 0, -1)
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
        Assert.Throws<FormatException>(() => new KingbaseMacAddress("08:00:2b:01:02"));
        Assert.Throws<FormatException>(() => new KingbaseMacAddress("08:00:2b:01:02:zz"));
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
}

internal static class NetworkTestExtensions
{
    internal static int PrefixLengthFromText(this KingbaseInet value) =>
        int.Parse(value.Text.Substring(value.Text.IndexOf('/') + 1), System.Globalization.CultureInfo.InvariantCulture);
}
