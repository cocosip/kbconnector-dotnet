using KingbaseConnector;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E145: MySQL type-code/flags to CLR and provider metadata mapping.</summary>
public sealed class MySqlTypeMapTests
{
    static PgMySqlColumn Column(byte type, ushort flags = 0, byte charset = 33) =>
        new("c", "db", "t", "c", charset, 0, type, flags, 0);

    [Fact]
    public void NumericAndTemporalTypeCodesMapToExactClrAndProviderTypes()
    {
        (byte Type, Type Clr, KingbaseDbType Provider)[] cases =
        [
            (0, typeof(decimal), KingbaseDbType.Numeric),
            (246, typeof(decimal), KingbaseDbType.Numeric),
            (1, typeof(sbyte), KingbaseDbType.SignedTinyint),
            (2, typeof(short), KingbaseDbType.Smallint),
            (3, typeof(int), KingbaseDbType.Integer),
            (4, typeof(float), KingbaseDbType.Real),
            (5, typeof(double), KingbaseDbType.Double),
            (8, typeof(long), KingbaseDbType.Bigint),
            (9, typeof(int), KingbaseDbType.Integer),
            (11, typeof(TimeSpan), KingbaseDbType.Time),
            (19, typeof(TimeSpan), KingbaseDbType.Time),
            (10, typeof(DateTime), KingbaseDbType.Timestamp),
            (12, typeof(DateTime), KingbaseDbType.Timestamp),
            (17, typeof(DateTime), KingbaseDbType.Timestamp),
            (18, typeof(DateTime), KingbaseDbType.Timestamp),
            (13, typeof(int), KingbaseDbType.Integer),
            (6, typeof(object), KingbaseDbType.Text)
        ];
        foreach (var item in cases)
        {
            var column = Column(item.Type);
            Assert.Equal(item.Clr, PgMySqlTypeMap.GetClrType(column));
            Assert.Equal(item.Provider, PgMySqlTypeMap.GetProviderType(column));
        }
    }

    [Fact]
    public void UnsignedFlagsChooseWiderUnsignedClrAndProviderTypes()
    {
        var tiny = Column(1, PgMySqlTypeMap.UnsignedFlag);
        Assert.Equal(typeof(byte), PgMySqlTypeMap.GetClrType(tiny));
        Assert.Equal(KingbaseDbType.UnsignedTinyint, PgMySqlTypeMap.GetProviderType(tiny));
        var shortColumn = Column(2, PgMySqlTypeMap.UnsignedFlag);
        Assert.Equal(typeof(ushort), PgMySqlTypeMap.GetClrType(shortColumn));
        Assert.Equal(KingbaseDbType.UnsignedInteger, PgMySqlTypeMap.GetProviderType(shortColumn));
        var longColumn = Column(3, PgMySqlTypeMap.UnsignedFlag);
        Assert.Equal(typeof(uint), PgMySqlTypeMap.GetClrType(longColumn));
        Assert.Equal(KingbaseDbType.UnsignedInteger, PgMySqlTypeMap.GetProviderType(longColumn));
        var longLong = Column(8, PgMySqlTypeMap.UnsignedFlag);
        Assert.Equal(typeof(ulong), PgMySqlTypeMap.GetClrType(longLong));
        Assert.Equal(KingbaseDbType.UnsignedBigint, PgMySqlTypeMap.GetProviderType(longLong));
        Assert.True(PgMySqlTypeMap.IsUnsigned(longLong));
        Assert.False(PgMySqlTypeMap.IsUnsigned(Column(8)));
    }

    [Fact]
    public void StringBlobEnumSetJsonAndBinaryFlagsMapCorrectly()
    {
        foreach (var code in new byte[] { 15, 253, 254, 245 })
            Assert.Equal(typeof(string), PgMySqlTypeMap.GetClrType(Column(code)));
        Assert.Equal(KingbaseDbType.Varchar, PgMySqlTypeMap.GetProviderType(Column(15)));
        Assert.Equal(KingbaseDbType.Varchar, PgMySqlTypeMap.GetProviderType(Column(253)));
        Assert.Equal(KingbaseDbType.Char, PgMySqlTypeMap.GetProviderType(Column(254)));
        Assert.Equal(KingbaseDbType.Json, PgMySqlTypeMap.GetProviderType(Column(245)));
        Assert.Equal(typeof(ulong), PgMySqlTypeMap.GetClrType(Column(16)));
        Assert.Equal(KingbaseDbType.Bit, PgMySqlTypeMap.GetProviderType(Column(16)));
        var enumColumn = Column(247, PgMySqlTypeMap.EnumFlag);
        Assert.True(PgMySqlTypeMap.IsEnumOrSet(enumColumn));
        Assert.Equal(typeof(string), PgMySqlTypeMap.GetClrType(enumColumn));
        Assert.Equal(KingbaseDbType.Text, PgMySqlTypeMap.GetProviderType(enumColumn));
        Assert.True(PgMySqlTypeMap.IsEnumOrSet(Column(248, PgMySqlTypeMap.SetFlag)));
        Assert.False(PgMySqlTypeMap.IsEnumOrSet(Column(254)));
        foreach (var code in new byte[] { 249, 250, 251, 252, 255 })
        {
            var blob = Column(code, PgMySqlTypeMap.BlobFlag);
            Assert.Equal(typeof(byte[]), PgMySqlTypeMap.GetClrType(blob));
            Assert.Equal(KingbaseDbType.Bytea, PgMySqlTypeMap.GetProviderType(blob));
            Assert.True(PgMySqlTypeMap.IsBlobOrGeometry(blob));
        }
        Assert.True(PgMySqlTypeMap.IsBinary(Column(15, PgMySqlTypeMap.BinaryFlag)));
        Assert.True(PgMySqlTypeMap.IsBinary(Column(15, charset: 63)));
        Assert.False(PgMySqlTypeMap.IsBinary(Column(15)));
        Assert.Throws<ArgumentNullException>(() => PgMySqlTypeMap.GetClrType(null!));
        Assert.Throws<ArgumentNullException>(() => PgMySqlTypeMap.GetProviderType(null!));
    }
}
