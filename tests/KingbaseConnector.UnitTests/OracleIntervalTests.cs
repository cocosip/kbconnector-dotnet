using KingbaseConnector;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.UnitTests;

public sealed class OracleIntervalTests
{
    [Theory]
    [InlineData("+000000001-02", 14)]
    [InlineData("-000000001-02", -14)]
    [InlineData("1-2", 14)]
    [InlineData("+000000000-00", 0)]
    [InlineData("178956970-07", KingbaseIntervalYm.MaxMonths)]
    public void YmIntervalPreservesSignedMonths(string text, long expected)
    {
        var value = KingbaseIntervalYm.Parse(text);
        Assert.Equal(expected, value.Months);
        Assert.True(KingbaseIntervalYm.TryParse(value.ToString(), out var roundTrip));
        Assert.Equal(value, roundTrip);
    }

    [Theory]
    [InlineData("999999999-12")]
    [InlineData("1000000000-00")]
    [InlineData("178956971-00")]
    [InlineData("178956970-08")]
    [InlineData("1-13")]
    [InlineData("")]
    public void YmIntervalRejectsMalformedOrOutOfRangeText(string text) =>
        Assert.Throws<FormatException>(() => KingbaseIntervalYm.Parse(text));

    [Theory]
    [InlineData("+000000001 02:03:04.123456789", 1, 7384123456789L)]
    [InlineData("-000000001 02:03:04.123456789", -1, -7384123456789L)]
    [InlineData("1 02:03:04", 1, 7384000000000L)]
    [InlineData("-0 00:00:00.000000001", 0, -1L)]
    [InlineData("+000000000 23:59:59.999999999", 0, 86399999999999L)]
    public void DsIntervalPreservesDaysAndNanoseconds(string text, int days, long nanoseconds)
    {
        var value = KingbaseIntervalDs.Parse(text);
        Assert.Equal(days, value.Days);
        Assert.Equal(nanoseconds, value.Nanoseconds);
        Assert.True(KingbaseIntervalDs.TryParse(value.ToString(), out var roundTrip));
        Assert.Equal(value, roundTrip);
    }

    [Theory]
    [InlineData("1 24:00:00")]
    [InlineData("1 00:60:00")]
    [InlineData("1 00:00:60")]
    [InlineData("1 00:00:00.1234567890")]
    [InlineData("1000000000 00:00:00")]
    public void DsIntervalRejectsMalformedOrOutOfRangeText(string text) =>
        Assert.Throws<FormatException>(() => KingbaseIntervalDs.Parse(text));

    [Fact]
    public void DsIntervalRejectsMixedSignsAndOutOfRangeComponents()
    {
        Assert.Throws<ArgumentException>(() => new KingbaseIntervalDs(1, -1));
        Assert.Throws<ArgumentException>(() => new KingbaseIntervalDs(-1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new KingbaseIntervalDs(0, KingbaseIntervalDs.MaxNanosecondsPerDay));
        Assert.Throws<ArgumentOutOfRangeException>(() => new KingbaseIntervalDs(KingbaseIntervalDs.MaxDays + 1, 0));
    }

    [Fact]
    public void BinaryCodecRoundTripsBothOracleIntervalLayouts()
    {
        var ym = new KingbaseIntervalYm(-14);
        var ds = new KingbaseIntervalDs(-1, -7384123456789L);
        var ymBytes = Assert.IsType<byte[]>(PgBinaryCopyCodec.Encode("oracle_yminterval", ym, 16));
        var dsBytes = Assert.IsType<byte[]>(PgBinaryCopyCodec.Encode("oracle_dsinterval", ds, 16));
        Assert.Equal(Convert.FromHexString("000000000000000000000000fffffff2"), ymBytes);
        Assert.Equal(Convert.FromHexString("fffff948bff1c2ebffffffff00000000"), dsBytes);
        Assert.Equal(ym, PgBinaryCopyCodec.Decode("oracle_yminterval", ymBytes));
        Assert.Equal(ds, PgBinaryCopyCodec.Decode("oracle_dsinterval", dsBytes));
        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode("oracle_yminterval", ds, 16));
    }
}
