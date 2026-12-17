using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E173: binary result-row decoding for native MySQL scalar types.</summary>
public sealed class MySqlBinaryCodecTests
{
    static PgMySqlColumn Column(byte type, ushort flags = 0) =>
        new("c", "", "", "c", 0, 0, type, flags, 0);

    static void AddUInt16(List<byte> packet, ushort value) { packet.Add((byte)value); packet.Add((byte)(value >> 8)); }
    static void AddUInt32(List<byte> packet, uint value)
    {
        packet.Add((byte)value); packet.Add((byte)(value >> 8)); packet.Add((byte)(value >> 16)); packet.Add((byte)(value >> 24));
    }
    static void AddUInt64(List<byte> packet, ulong value)
    {
        for (var i = 0; i < 8; i++) packet.Add((byte)(value >> (i * 8)));
    }
    static void AddLenEnc(List<byte> packet, byte[] bytes)
    {
        packet.Add((byte)bytes.Length);
        packet.AddRange(bytes);
    }

    [Fact]
    public void DecodesSignedUnsignedNumericTemporalTextBlobBitAndNullColumns()
    {
        var columns = new[]
        {
            Column(0x01), Column(0x01, PgMySqlTypeMap.UnsignedFlag), Column(0x02), Column(0x0D),
            Column(0x03), Column(0x03, PgMySqlTypeMap.UnsignedFlag), Column(0x08),
            Column(0x08, PgMySqlTypeMap.UnsignedFlag), Column(0x04), Column(0x05), Column(0xF6),
            Column(0xFD), Column(0xFC), Column(0x10), Column(0x0A), Column(0x0C), Column(0x0B), Column(0x03)
        };
        var packet = new List<byte> { 0x00, 0x00, 0x00, 0x08 };
        packet.Add(unchecked((byte)(sbyte)-5));
        packet.Add(200);
        AddUInt16(packet, unchecked((ushort)-1234));
        AddUInt16(packet, 2024);
        AddUInt32(packet, unchecked((uint)-123456));
        AddUInt32(packet, 4000000000);
        AddUInt64(packet, unchecked((ulong)-1L));
        AddUInt64(packet, ulong.MaxValue);
        packet.AddRange(BitConverter.GetBytes(1.5f));
        packet.AddRange(BitConverter.GetBytes(2.25d));
        AddLenEnc(packet, Encoding.ASCII.GetBytes("123.45"));
        AddLenEnc(packet, Encoding.UTF8.GetBytes("中文"));
        AddLenEnc(packet, new byte[] { 0, 255 });
        AddLenEnc(packet, new byte[] { 1, 2 });
        packet.Add(4); AddUInt16(packet, 2024); packet.Add(2); packet.Add(3);
        packet.Add(11); AddUInt16(packet, 2024); packet.AddRange(new byte[] { 2, 3, 4, 5, 6 }); AddUInt32(packet, 123456);
        packet.Add(12); packet.Add(1); AddUInt32(packet, 1); packet.AddRange(new byte[] { 1, 4, 5 }); AddUInt32(packet, 7);

        var row = PgMySqlBinary.DecodeRow(columns, packet.ToArray());
        Assert.Equal(18, row.Length);
        Assert.Equal("-5", Encoding.ASCII.GetString(row[0]!));
        Assert.Equal("200", Encoding.ASCII.GetString(row[1]!));
        Assert.Equal("-1234", Encoding.ASCII.GetString(row[2]!));
        Assert.Equal("2024", Encoding.ASCII.GetString(row[3]!));
        Assert.Equal("-123456", Encoding.ASCII.GetString(row[4]!));
        Assert.Equal("4000000000", Encoding.ASCII.GetString(row[5]!));
        Assert.Equal("-1", Encoding.ASCII.GetString(row[6]!));
        Assert.Equal("18446744073709551615", Encoding.ASCII.GetString(row[7]!));
        Assert.Equal("1.5", Encoding.ASCII.GetString(row[8]!));
        Assert.Equal("2.25", Encoding.ASCII.GetString(row[9]!));
        Assert.Equal("123.45", Encoding.ASCII.GetString(row[10]!));
        Assert.Equal("中文", Encoding.UTF8.GetString(row[11]!));
        Assert.Equal(new byte[] { 0, 255 }, row[12]);
        Assert.Equal(new byte[] { 1, 2 }, row[13]);
        Assert.Equal("2024-02-03", Encoding.ASCII.GetString(row[14]!));
        Assert.Equal("2024-02-03 04:05:06.123456", Encoding.ASCII.GetString(row[15]!));
        Assert.Equal("-25:04:05.000007", Encoding.ASCII.GetString(row[16]!));
        Assert.Null(row[17]);
    }

    [Fact]
    public void RejectsUnknownColumnTypesAndTrailingBinaryBytes()
    {
        var unknown = new[] { Column(0x99) };
        Assert.Throws<IOException>(() => PgMySqlBinary.DecodeRow(unknown, new byte[] { 0x00, 0x00 }));
        var known = new[] { Column(0x03) };
        Assert.Throws<IOException>(() => PgMySqlBinary.DecodeRow(known, new byte[] { 0x00, 0x00, 1, 2, 3, 4, 5 }));
    }

    [Fact]
    public void BuildExecuteEncodesTypedParametersDatesTimesAndNullBitmap()
    {
        var time = -(TimeSpan.FromDays(1) + TimeSpan.FromHours(1) + TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(5) + TimeSpan.FromTicks(70));
        var parameters = new[]
        {
            new KingbaseParameter("a", (sbyte)-2),
            new KingbaseParameter("b", (byte)250),
            new KingbaseParameter("c", 1.5f),
            new KingbaseParameter("d", 2.25d),
            new KingbaseParameter("e", 123.45m),
            new KingbaseParameter("f", new DateTime(2024, 2, 3, 4, 5, 6).AddTicks(1234560)),
            new KingbaseParameter("g", time),
            new KingbaseParameter("h", new byte[] { 0, 255 }),
            new KingbaseParameter("i", "中"),
            new KingbaseParameter("j", DBNull.Value)
        };
        var expected = new List<byte>
        {
            0x17, 3, 0, 0, 0, 0, 1, 0, 0, 0,
            0, 2, 1,
            0x01, 0, 0, 0x01, 0, 0x80, 0x04, 0, 0, 0x05, 0, 0, 0xF6, 0, 0,
            0x0C, 0, 0, 0x0B, 0, 0, 0xFC, 0, 0, 0xFD, 0, 0, 0x06, 0, 0,
            0xFE, 0xFA
        };
        expected.AddRange(BitConverter.GetBytes(1.5f));
        expected.AddRange(BitConverter.GetBytes(2.25d));
        AddLenEnc(expected, Encoding.ASCII.GetBytes("123.45"));
        expected.Add(11); AddUInt16(expected, 2024); expected.AddRange(new byte[] { 2, 3, 4, 5, 6 }); AddUInt32(expected, 123456);
        expected.Add(12); expected.Add(1); AddUInt32(expected, 1); expected.AddRange(new byte[] { 1, 4, 5 }); AddUInt32(expected, 7);
        AddLenEnc(expected, new byte[] { 0, 255 });
        AddLenEnc(expected, Encoding.UTF8.GetBytes("中"));

        Assert.Equal(expected, PgMySqlBinary.BuildExecute(3, parameters));
    }
}
