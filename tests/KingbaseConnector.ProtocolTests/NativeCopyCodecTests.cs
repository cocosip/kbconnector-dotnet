using KingbaseConnector;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E114: binary COPY codecs for the native scalar types of the compatibility modes.</summary>
public sealed class NativeCopyCodecTests
{
    [Theory]
    [InlineData("sbyte", (sbyte)-128, "80")]
    [InlineData("sbyte", (sbyte)-5, "FB")]
    [InlineData("sbyte", (sbyte)127, "7F")]
    [InlineData("byte", (byte)0, "00")]
    [InlineData("byte", (byte)250, "FA")]
    [InlineData("uint4", 0U, "00000000")]
    [InlineData("uint4", 1U, "00000001")]
    [InlineData("uint4", uint.MaxValue, "FFFFFFFF")]
    [InlineData("uint8", 0UL, "0000000000000000")]
    [InlineData("uint8", 1UL, "0000000000000001")]
    [InlineData("uint8", ulong.MaxValue, "FFFFFFFFFFFFFFFF")]
    [InlineData("sqlserver_bit", false, "00")]
    [InlineData("sqlserver_bit", true, "01")]
    public void OneByteAndWideIntegerLayoutsAreBigEndian(string name, object value, string hex)
    {
        var bytes = PgBinaryCopyCodec.Encode(name, value, PgBinaryCopyCodec.MaxRowBytes);
        Assert.Equal(Convert.FromHexString(hex), bytes!);
        Assert.Equal(value, PgBinaryCopyCodec.Decode(name, bytes!));
        Assert.Throws<ArgumentException>(() => PgBinaryCopyCodec.Encode(name, value, bytes!.Length - 1));
    }

    [Theory]
    [InlineData("sbyte", 1)]
    [InlineData("byte", 1)]
    [InlineData("uint4", 1)]
    [InlineData("uint8", 1)]
    [InlineData("sqlserver_bit", 1)]
    public void NativeLayoutsRequireTheirExactClrType(string name, int wrong)
    {
        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode(name, wrong, 16));
        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode(name, "1", 16));
        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode(name, new byte[] { 1 }, 16));
    }

    [Theory]
    [InlineData("sbyte", "")]
    [InlineData("sbyte", "0000")]
    [InlineData("byte", "00FF")]
    [InlineData("uint4", "0000")]
    [InlineData("uint4", "0000000001")]
    [InlineData("uint8", "00000000000000")]
    [InlineData("sqlserver_bit", "")]
    [InlineData("sqlserver_bit", "0001")]
    public void NativeLayoutsRejectWrongLengths(string name, string hex)
    {
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode(name, Convert.FromHexString(hex)));
    }

    [Fact]
    public void SqlServerBitRejectsANonBooleanByte()
    {
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("sqlserver_bit", [2]));
    }

    [Fact]
    public async Task NativeSelectorsResolveToTheirOwnCatalogIdentityAndLayout()
    {
        var mysql = await NativeScalarTests.Load(KingbaseCompatibilityMode.MySql);
        Assert.Equal(["sbyte"], PgBinaryCopyCodec.Resolve(mysql, [KingbaseDbType.SignedTinyint]));
        Assert.Equal(["uint4"], PgBinaryCopyCodec.Resolve(mysql, [KingbaseDbType.UnsignedInteger]));
        Assert.Equal(["uint8"], PgBinaryCopyCodec.Resolve(mysql, [KingbaseDbType.UnsignedBigint]));
        Assert.Equal(["varchar"], PgBinaryCopyCodec.Resolve(mysql, [KingbaseDbType.VarcharByte]));
        Assert.Equal(["bpchar"], PgBinaryCopyCodec.Resolve(mysql, [KingbaseDbType.CharByte]));
        // The one-byte catalog type carries the signedness of its mode, so the other selector is refused.
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(mysql, [KingbaseDbType.UnsignedTinyint]));
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(mysql, [KingbaseDbType.SqlServerBit]));
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(mysql, [KingbaseDbType.NChar]));

        var sqlServer = await NativeScalarTests.Load(KingbaseCompatibilityMode.SqlServer);
        Assert.Equal(["byte"], PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.UnsignedTinyint]));
        Assert.Equal(["sqlserver_bit"], PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.SqlServerBit]));
        Assert.Equal(["bpchar"], PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.NChar]));
        Assert.Equal(["varchar"], PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.NVarchar]));
        Assert.Equal(["sbyte"], PgBinaryCopyCodec.Resolve(await NativeScalarTests.Load(KingbaseCompatibilityMode.MySql),
            [KingbaseDbType.SignedTinyint]));
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.SignedTinyint]));

        // The types are native identities, so a PG-mode catalog without them refuses the selectors.
        var postgreSql = await NativeScalarTests.Load(KingbaseCompatibilityMode.PostgreSql);
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(postgreSql, [KingbaseDbType.VarcharByte]));
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(postgreSql, [KingbaseDbType.SqlServerBit]));
    }

    [Fact]
    public async Task NativeSelectorsKeepTheirLayoutsInOneCopyRow()
    {
        var mysql = await NativeScalarTests.Load(KingbaseCompatibilityMode.MySql);
        Assert.Equal(["sbyte", "uint4", "uint8", "varchar"],
            PgBinaryCopyCodec.Resolve(mysql, [KingbaseDbType.SignedTinyint, KingbaseDbType.UnsignedInteger,
                KingbaseDbType.UnsignedBigint, KingbaseDbType.VarcharByte]));
        Assert.Throws<ArgumentException>(() => PgBinaryCopyCodec.Resolve(mysql,
            Enumerable.Repeat(KingbaseDbType.UnsignedBigint, 1025).ToArray()));
    }
}
