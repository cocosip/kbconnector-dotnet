using System.Numerics;
using KingbaseConnector;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E115: binary COPY layouts for the native temporal types and the wide int16 type.</summary>
public sealed class NativeTemporalCopyCodecTests
{
    [Theory]
    [InlineData("oracle_date", "2024-05-06 07:08:09", "0002BAC280198840")]
    [InlineData("sqlserver_datetime", "2024-05-06 07:08:09", "0002BAC280198840")]
    [InlineData("mysql_datetime", "2024-05-06 07:08:09", "0002BAC280198840")]
    [InlineData("sqlserver_smalldatetime", "2024-05-06 07:08:00", "0002BAC27F903400")]
    public void CalendarLayoutsCarryMicrosecondsFromThePgEpoch(string name, string text, string hex)
    {
        var value = DateTime.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var bytes = PgBinaryCopyCodec.Encode(name, value, PgBinaryCopyCodec.MaxRowBytes);
        Assert.Equal(Convert.FromHexString(hex), bytes!);
        Assert.Throws<ArgumentException>(() => PgBinaryCopyCodec.Encode(name, value, bytes!.Length - 1));
    }

    [Fact]
    public void DateTime2KeepsHundredNanosecondTicks()
    {
        var value = new DateTime(2024, 5, 6, 7, 8, 9).AddTicks(1234567);
        Assert.Equal(Convert.FromHexString("001B4B9901122907"), PgBinaryCopyCodec.Encode("sqlserver_datetime2", value, 16)!);
        Assert.Equal(value, PgBinaryCopyCodec.Decode("sqlserver_datetime2", Convert.FromHexString("001B4B9901122907")));
    }

    [Theory]
    [InlineData("sqlserver_date", "2024-05-06", "000022BC")]
    [InlineData("mysql_date", "2024-05-06", "000022BC")]
    public void NativeDatesCarryDaysFromThePgEpoch(string name, string text, string hex)
    {
        var value = DateTime.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(Convert.FromHexString(hex), PgBinaryCopyCodec.Encode(name, value, 16)!);
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode(name, [0, 0, 0]));
    }

    [Fact]
    public void NativeDateDecodesToItsProviderValue()
    {
        Assert.Equal(KingbaseDate.Parse("2024-05-06"), PgBinaryCopyCodec.Decode("sqlserver_date", Convert.FromHexString("000022BC")));
        Assert.Equal(KingbaseMySqlDate.Parse("2024-05-06"), PgBinaryCopyCodec.Decode("mysql_date", Convert.FromHexString("000022BC")));
        Assert.Equal(KingbaseTimestamp.Parse("2024-05-06 07:08:09"), PgBinaryCopyCodec.Decode("oracle_date", Convert.FromHexString("0002BAC280198840")));
        Assert.Equal(KingbaseMySqlDateTime.Parse("2024-05-06 07:08:09"),
            PgBinaryCopyCodec.Decode("mysql_datetime", Convert.FromHexString("0002BAC280198840")));
        Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 9), PgBinaryCopyCodec.Decode("sqlserver_datetime", Convert.FromHexString("0002BAC280198840")));
        Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 0), PgBinaryCopyCodec.Decode("sqlserver_smalldatetime", Convert.FromHexString("0002BAC27F903400")));
    }

    [Fact]
    public void SqlServerTimeCarriesHundredNanosecondTicksBelowOneDay()
    {
        var value = new TimeSpan(7, 8, 9).Add(TimeSpan.FromTicks(1234567));
        Assert.Equal(Convert.FromHexString("0000003BCFE92907"), PgBinaryCopyCodec.Encode("sqlserver_time", value, 16)!);
        Assert.Equal(value, PgBinaryCopyCodec.Decode("sqlserver_time", Convert.FromHexString("0000003BCFE92907")));
        // A clock at or beyond 24 hours belongs to no SQL Server TIME value.
        Assert.Throws<ArgumentOutOfRangeException>(() => PgBinaryCopyCodec.Encode("sqlserver_time", TimeSpan.FromHours(24), 16));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("sqlserver_time", Big(TimeSpan.TicksPerDay)));
    }

    [Theory]
    [InlineData("00000005FB2F0840", 7, 8, 9)]
    [InlineData("FFFFFFFF296C5C00", -1, 0, 0)]
    [InlineData("00000019254D3800", 30, 0, 0)]
    public void MySqlTimeCarriesSignedMicrosecondsAsADuration(string hex, int hours, int minutes, int seconds)
    {
        var value = new TimeSpan(hours, minutes, seconds);
        Assert.Equal(Convert.FromHexString(hex), PgBinaryCopyCodec.Encode("mysql_time", value, 16)!);
        Assert.Equal(value, PgBinaryCopyCodec.Decode("mysql_time", Convert.FromHexString(hex)));
    }

    [Fact]
    public void MySqlTimeRejectsValuesBeyondItsDurationRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PgBinaryCopyCodec.Encode("mysql_time", TimeSpan.FromHours(839), 16));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("mysql_time", Big(-PgNativeTemporalText.MySqlTimeLimit / 10 - 1)));
    }

    [Fact]
    public void MySqlYearIsANativeInt4Domain()
    {
        Assert.Equal(Convert.FromHexString("000007E8"), PgBinaryCopyCodec.Encode("mysql_year", 2024, 16)!);
        Assert.Equal(2024, PgBinaryCopyCodec.Decode("mysql_year", Convert.FromHexString("000007E8")));
        Assert.Equal(0, PgBinaryCopyCodec.Decode("mysql_year", Convert.FromHexString("00000000")));
        Assert.Throws<ArgumentOutOfRangeException>(() => PgBinaryCopyCodec.Encode("mysql_year", 1800, 16));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("mysql_year", Convert.FromHexString("00000708")));
    }

    [Fact]
    public void WideInt16IsATwoComplementSixteenByteField()
    {
        var value = BigInteger.Parse("12345678901234567890123456789012345678", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(Convert.FromHexString("0949B0F6F0023313C4499050DE38F34E"), PgBinaryCopyCodec.Encode("int16", value, 16)!);
        Assert.Equal(value, PgBinaryCopyCodec.Decode("int16", Convert.FromHexString("0949B0F6F0023313C4499050DE38F34E")));
        Assert.Equal(BigInteger.MinusOne, PgBinaryCopyCodec.Decode("int16", Convert.FromHexString("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF")));
        Assert.Equal(BigInteger.Parse("-170141183460469231731687303715884105728", System.Globalization.CultureInfo.InvariantCulture),
            PgBinaryCopyCodec.Decode("int16", Convert.FromHexString("80000000000000000000000000000000")));
        Assert.Equal(BigInteger.Parse("18446744073709551615", System.Globalization.CultureInfo.InvariantCulture),
            PgBinaryCopyCodec.Decode("int16", Convert.FromHexString("0000000000000000FFFFFFFFFFFFFFFF")));
        Assert.Throws<ArgumentOutOfRangeException>(() => PgBinaryCopyCodec.Encode("int16", BigInteger.One << 127, 16));
        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode("int16", 1, 16));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("int16", new byte[8]));
    }

    [Fact]
    public void NativeCalendarsRejectTheirOutOfContractInputs()
    {
        // Oracle DATE keeps whole seconds and SQL Server calendars keep their documented ranges and precisions.
        Assert.Throws<ArgumentException>(() => PgBinaryCopyCodec.Encode("oracle_date", new DateTime(2024, 5, 6, 7, 8, 9).AddMilliseconds(500), 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => PgBinaryCopyCodec.Encode("sqlserver_datetime", new DateTime(1700, 1, 1), 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => PgBinaryCopyCodec.Encode("sqlserver_smalldatetime", new DateTime(1880, 1, 1), 16));
        Assert.Throws<FormatException>(() => PgBinaryCopyCodec.Encode("sqlserver_smalldatetime", new DateTime(2024, 5, 6, 7, 8, 30), 16));
        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode("sqlserver_date", 20240506, 16));
        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode("mysql_year", "2024", 16));
    }

    [Fact]
    public void NativeCalendarDecodeRejectsMalformedFields()
    {
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("oracle_date", Convert.FromHexString("0002BAC280198841")));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("oracle_date", Convert.FromHexString("FFFFFFFFFFFFFFFF")));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("sqlserver_datetime", Convert.FromHexString("7FFFFFFFFFFFFFFF")));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("mysql_datetime", Convert.FromHexString("7FFFFFFFFFFFFFFF")));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("sqlserver_date", Convert.FromHexString("7FFFFFFF")));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("mysql_date", Convert.FromHexString("7FFFFFFF")));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("sqlserver_time", Big(TimeSpan.TicksPerDay + 1)));
    }

    [Fact]
    public void MySqlTimestampBinaryCopyCarriesAnExplicitUtcInstant()
    {
        var expected = Convert.FromHexString("0002BAC280198840");
        var utc = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);
        Assert.Equal(expected, PgBinaryCopyCodec.Encode("mysql_timestamp", utc, expected.Length)!);
        Assert.Equal(expected, PgBinaryCopyCodec.Encode("mysql_timestamp",
            new DateTimeOffset(2024, 5, 6, 12, 38, 9, TimeSpan.FromMinutes(330)), expected.Length)!);
        Assert.Equal(expected, PgBinaryCopyCodec.Encode("mysql_timestamp",
            new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc), expected.Length)!);
        Assert.Equal(expected, PgBinaryCopyCodec.Encode("mysql_timestamp",
            KingbaseTimestampTz.Parse("2024-05-06 07:08:09+00"), expected.Length)!);
        var decoded = Assert.IsType<KingbaseTimestampTz>(PgBinaryCopyCodec.Decode("mysql_timestamp", expected));
        Assert.Equal(KingbaseTimestampTz.Parse("2024-05-06 07:08:09+00"), decoded);
        Assert.Equal(TimeSpan.Zero, decoded.ToDateTimeOffset().Offset);

        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode("mysql_timestamp",
            new DateTime(2024, 5, 6, 7, 8, 9), expected.Length));
        Assert.Throws<InvalidCastException>(() => PgBinaryCopyCodec.Encode("mysql_timestamp",
            KingbaseMySqlDateTime.Parse("2024-05-06 07:08:09"), expected.Length));
        Assert.Throws<ArgumentException>(() => PgBinaryCopyCodec.Encode("mysql_timestamp", utc, expected.Length - 1));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("mysql_timestamp", new byte[4]));
        Assert.Throws<IOException>(() => PgBinaryCopyCodec.Decode("mysql_timestamp", Convert.FromHexString("7FFFFFFFFFFFFFFE")));
    }

    [Fact]
    public async Task NativeTemporalSelectorsResolveThroughTheirOwnCatalogIdentities()
    {
        var sqlServer = await NativeTemporalTests.Load(KingbaseCompatibilityMode.SqlServer);
        Assert.Equal(["sqlserver_date"], PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.SqlServerDate]));
        Assert.Equal(["sqlserver_datetime"], PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.SqlServerDateTime]));
        Assert.Equal(["sqlserver_datetime2"], PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.SqlServerDateTime2]));
        Assert.Equal(["sqlserver_smalldatetime"], PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.SqlServerSmallDateTime]));
        Assert.Equal(["sqlserver_time"], PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.SqlServerTime]));
        Assert.Equal(["int16"], PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.Int128]));
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.MySqlDate]));
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(sqlServer, [KingbaseDbType.OracleDate]));

        var mySql = await NativeTemporalTests.Load(KingbaseCompatibilityMode.MySql);
        Assert.Equal(["mysql_date"], PgBinaryCopyCodec.Resolve(mySql, [KingbaseDbType.MySqlDate]));
        Assert.Equal(["mysql_datetime"], PgBinaryCopyCodec.Resolve(mySql, [KingbaseDbType.MySqlDateTime]));
        Assert.Equal(["mysql_timestamp"], PgBinaryCopyCodec.Resolve(mySql, [KingbaseDbType.MySqlTimestamp]));
        Assert.Equal(["mysql_time"], PgBinaryCopyCodec.Resolve(mySql, [KingbaseDbType.MySqlTime]));
        Assert.Equal(["mysql_year"], PgBinaryCopyCodec.Resolve(mySql, [KingbaseDbType.MySqlYear]));
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(mySql, [KingbaseDbType.SqlServerDate]));

        var oracle = await NativeTemporalTests.Load(KingbaseCompatibilityMode.Oracle);
        Assert.Equal(["oracle_date"], PgBinaryCopyCodec.Resolve(oracle, [KingbaseDbType.OracleDate]));
        Assert.Throws<NotSupportedException>(() => PgBinaryCopyCodec.Resolve(oracle, [KingbaseDbType.SqlServerDateTime]));
    }

    static byte[] Big(long value)
    {
        var bytes = new byte[8];
        for (var index = 7; index >= 0; index--) { bytes[index] = (byte)value; value >>= 8; }
        return bytes;
    }
}
