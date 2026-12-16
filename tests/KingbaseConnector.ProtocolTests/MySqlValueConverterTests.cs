using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E146: raw MySQL text-protocol bytes convert to mapped CLR values.</summary>
public sealed class MySqlValueConverterTests
{
    static PgMySqlColumn Column(byte type, ushort flags = 0, byte charset = 33) =>
        new("c", "db", "t", "c", charset, 0, type, flags, 0);
    static byte[] Text(string value) => Encoding.UTF8.GetBytes(value);

    [Fact]
    public void NumericAndTemporalTextConvertToMappedClrTypes()
    {
        Assert.Equal((sbyte)-7, PgMySqlValueConverter.Convert(Column(1), Text("-7")));
        Assert.Equal((byte)200, PgMySqlValueConverter.Convert(Column(1, PgMySqlTypeMap.UnsignedFlag), Text("200")));
        Assert.Equal((short)-300, PgMySqlValueConverter.Convert(Column(2), Text("-300")));
        Assert.Equal((ushort)60000, PgMySqlValueConverter.Convert(Column(2, PgMySqlTypeMap.UnsignedFlag), Text("60000")));
        Assert.Equal(-123456, PgMySqlValueConverter.Convert(Column(3), Text("-123456")));
        Assert.Equal(4000000000u, PgMySqlValueConverter.Convert(Column(3, PgMySqlTypeMap.UnsignedFlag), Text("4000000000")));
        Assert.Equal(1234567890123L, PgMySqlValueConverter.Convert(Column(8), Text("1234567890123")));
        Assert.Equal(ulong.MaxValue, PgMySqlValueConverter.Convert(Column(8, PgMySqlTypeMap.UnsignedFlag), Text("18446744073709551615")));
        Assert.Equal(12345.67m, PgMySqlValueConverter.Convert(Column(246), Text("12345.67")));
        Assert.Equal(1.5f, PgMySqlValueConverter.Convert(Column(4), Text("1.5")));
        Assert.Equal(2.25d, PgMySqlValueConverter.Convert(Column(5), Text("2.25")));
        Assert.Equal(2024, PgMySqlValueConverter.Convert(Column(13), Text("2024")));
        Assert.Equal(new DateTime(2024, 2, 3, 4, 5, 6), PgMySqlValueConverter.Convert(Column(12), Text("2024-02-03 04:05:06")));
        Assert.Equal(new DateTime(2024, 2, 3), PgMySqlValueConverter.Convert(Column(10), Text("2024-02-03")));
        Assert.Equal(new TimeSpan(25, 2, 3), PgMySqlValueConverter.Convert(Column(11), Text("25:02:03")));
        Assert.Equal(-new TimeSpan(0, 1, 2, 3, 500), PgMySqlValueConverter.Convert(Column(19), Text("-01:02:03.5")));
    }

    [Fact]
    public void StringsBlobsBitEnumSetJsonAndNullConvertCorrectly()
    {
        var text = Encoding.UTF8.GetBytes("héllo");
        Assert.Equal("héllo", PgMySqlValueConverter.Convert(Column(15), text));
        Assert.Equal("héllo", PgMySqlValueConverter.Convert(Column(247, PgMySqlTypeMap.EnumFlag), text));
        Assert.Equal("{\"a\":1}", PgMySqlValueConverter.Convert(Column(245), Text("{\"a\":1}")));
        var blob = new byte[] { 0, 255, 128 };
        Assert.Same(blob, PgMySqlValueConverter.Convert(Column(252, PgMySqlTypeMap.BlobFlag), blob));
        Assert.Equal(blob, PgMySqlValueConverter.Convert(Column(255), blob));
        var binaryVarchar = Column(253, PgMySqlTypeMap.BinaryFlag);
        Assert.Equal(blob, PgMySqlValueConverter.Convert(binaryVarchar, blob));
        Assert.Equal(0x00FF80UL, PgMySqlValueConverter.Convert(Column(16), blob));
        Assert.Equal(0UL, PgMySqlValueConverter.Convert(Column(16), Array.Empty<byte>()));
        Assert.Null(PgMySqlValueConverter.Convert(Column(3), null));
    }

    [Fact]
    public void InvalidOrOverflowValuesFailWithFormatException()
    {
        Assert.Throws<FormatException>(() => PgMySqlValueConverter.Convert(Column(1), Text("128")));
        Assert.Throws<FormatException>(() => PgMySqlValueConverter.Convert(Column(8, PgMySqlTypeMap.UnsignedFlag), Text("-1")));
        Assert.Throws<FormatException>(() => PgMySqlValueConverter.Convert(Column(3), Text("abc")));
        Assert.Throws<FormatException>(() => PgMySqlValueConverter.Convert(Column(12), Text("0000-00-00 00:00:00")));
        Assert.Throws<FormatException>(() => PgMySqlValueConverter.Convert(Column(11), Text("12:60:00")));
        Assert.Throws<FormatException>(() => PgMySqlValueConverter.Convert(Column(16), new byte[9]));
        Assert.Throws<ArgumentNullException>(() => PgMySqlValueConverter.Convert(null!, Text("x")));
    }
}
