using System.Collections;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

public sealed class PgMySqlBitTests
{
    static BitArray Bits(string value)
    {
        var bits = new BitArray(value.Length);
        for (var i = 0; i < value.Length; i++) bits[i] = value[i] == '1';
        return bits;
    }

    static string Text(BitArray bits)
    {
        var chars = new char[bits.Length];
        for (var i = 0; i < bits.Length; i++) chars[i] = bits[i] ? '1' : '0';
        return new string(chars);
    }

    [Fact]
    public void WireFormatUsesEightByteBitCountAndMsbPackedBits()
    {
        Assert.Equal("000000000000000000", Convert.ToHexString(PgMySqlBit.Encode(new BitArray(0))));
        Assert.Equal("0000000000000003A0", Convert.ToHexString(PgMySqlBit.Encode(Bits("101"))));
        Assert.Equal("0000000000000004F0", Convert.ToHexString(PgMySqlBit.Encode(Bits("1111"))));
        Assert.Equal(0, PgMySqlBit.Decode(PgMySqlBit.Encode(new BitArray(0))).Length);
        Assert.Equal("101", Text(PgMySqlBit.Decode(Convert.FromHexString("0000000000000003A0"))));
        var wide = Bits("1001000110100000");
        Assert.Equal(wide.Length, PgMySqlBit.Decode(PgMySqlBit.Encode(wide)).Length);
        Assert.Equal("1001000110100000", Text(PgMySqlBit.Decode(PgMySqlBit.Encode(wide))));
    }

    [Fact]
    public void PrefixedHexTextRoundTripsSignificantBitsAndZero()
    {
        Assert.Equal("0x00", PgMySqlBit.EncodeText(new BitArray(0)));
        Assert.Equal("0x05", PgMySqlBit.EncodeText(Bits("101")));
        Assert.Equal("0x80", PgMySqlBit.EncodeText(Bits("10000000")));
        Assert.Equal("101", Text(PgMySqlBit.FromBigEndianBytes([5])));
        Assert.Equal("101", Text(PgMySqlBit.FromBigEndianBytes([0, 5])));
        Assert.Equal("10000000", Text(PgMySqlBit.FromBigEndianBytes([0x80])));
        Assert.Equal("10000000", Text(PgMySqlBit.FromBigEndianBytes([0, 0, 0x80])));
        Assert.Equal(13, PgMySqlBit.FromBigEndianBytes([0x12, 0x34]).Length);
        Assert.Equal(16, PgMySqlBit.FromBigEndianBytes([0xFF, 0xFF]).Length);
        Assert.Equal(0, PgMySqlBit.FromBigEndianBytes([0, 0]).Length);
    }

    [Fact]
    public void MalformedBinaryPayloadsRejectWithoutTruncatingOrPadding()
    {
        Assert.Throws<IOException>(() => PgMySqlBit.Decode(new byte[8]));
        Assert.Throws<IOException>(() => PgMySqlBit.Decode(Convert.FromHexString("0000000000000009A0")));
        Assert.Throws<IOException>(() => PgMySqlBit.Decode(Convert.FromHexString("0000000000000002C1")));
        Assert.Throws<IOException>(() => PgMySqlBit.Decode(Convert.FromHexString("0000000000000003A1")));
        Assert.Throws<IOException>(() => PgMySqlBit.Decode(Convert.FromHexString("FFFFFFFFFFFFFFFF00")));
        Assert.Throws<IOException>(() => PgMySqlBit.Decode(Convert.FromHexString("00000000000000FF00")));
    }
}
