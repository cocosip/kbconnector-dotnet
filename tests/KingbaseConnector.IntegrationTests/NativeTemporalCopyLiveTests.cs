using System.Numerics;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.IntegrationTests;

// E115 LIVE: binary COPY carries the native temporal layouts and the wide int16 field of each mode.
public sealed class NativeTemporalCopyLiveTests
{
    [LiveTheory(true)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    public Task OracleDateAndWideInt16RoundTripThroughBinaryCopy(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = await Open(settings, token);
        await Execute(connection, "CREATE TEMPORARY TABLE kb_native_temporal(d date, w pg_catalog.int16)", token);
        KingbaseDbType[] selectors = [KingbaseDbType.OracleDate, KingbaseDbType.Int128];
        var wide = BigInteger.Parse("12345678901234567890123456789012345678", System.Globalization.CultureInfo.InvariantCulture);
        await using (var import = await connection.BeginBinaryImportAsync(
            "COPY kb_native_temporal(d, w) FROM STDIN (FORMAT binary)", selectors, token))
        {
            await import.WriteRowAsync([new DateTime(2024, 5, 6, 7, 8, 9), wide], token);
            await import.WriteRowAsync([null, null], token);
            Assert.Equal(2UL, await import.CompleteAsync(token));
        }
        await using (var select = new KingbaseCommand("SELECT (d)::text, (w)::text FROM kb_native_temporal", connection))
        {
            await using var reader = await select.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("2024-05-06 07:08:09", reader.GetString(0));
            Assert.Equal("12345678901234567890123456789012345678", reader.GetString(1));
            Assert.True(await reader.ReadAsync(token));
            Assert.True(reader.IsDBNull(0));
            Assert.True(reader.IsDBNull(1));
            Assert.False(await reader.ReadAsync(token));
        }
        await using var export = await connection.BeginBinaryExportAsync(
            "COPY (SELECT d, w FROM kb_native_temporal) TO STDOUT (FORMAT binary)", selectors, token);
        var row = await export.ReadRowAsync(token);
        Assert.NotNull(row);
        Assert.Equal(KingbaseTimestamp.Parse("2024-05-06 07:08:09"), row![0]);
        Assert.Equal(wide, row[1]);
        var empty = await export.ReadRowAsync(token);
        Assert.NotNull(empty);
        Assert.All(empty!, value => Assert.Equal(DBNull.Value, value));
        Assert.Null(await export.ReadRowAsync(token));
    });

    [LiveTheory(true)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task SqlServerNativeTemporalsRoundTripThroughBinaryCopy(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = await Open(settings, token);
        await Execute(connection, "CREATE TEMPORARY TABLE kb_native_temporal(d sys.date, dt sys.datetime, " +
            "dt2 sys.datetime2, sdt sys.smalldatetime, t sys.time)", token);
        KingbaseDbType[] selectors = [KingbaseDbType.SqlServerDate, KingbaseDbType.SqlServerDateTime,
            KingbaseDbType.SqlServerDateTime2, KingbaseDbType.SqlServerSmallDateTime, KingbaseDbType.SqlServerTime];
        var datetime = new DateTime(2024, 5, 6, 7, 8, 9, 123);
        var datetime2 = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Unspecified).AddTicks(1234567);
        var small = new DateTime(2024, 5, 6, 7, 8, 0);
        var clock = new TimeSpan(7, 8, 9).Add(TimeSpan.FromTicks(1234567));
        await using (var import = await connection.BeginBinaryImportAsync(
            "COPY kb_native_temporal(d, dt, dt2, sdt, t) FROM STDIN (FORMAT binary)", selectors, token))
        {
            await import.WriteRowAsync([new DateTime(2024, 5, 6), datetime, datetime2, small, clock], token);
            await import.WriteRowAsync([null, null, null, null, null], token);
            Assert.Equal(2UL, await import.CompleteAsync(token));
        }
        await using (var select = new KingbaseCommand(
            "SELECT (d)::text, (dt)::text, (dt2)::text, (sdt)::text, (t)::text FROM kb_native_temporal", connection))
        {
            await using var reader = await select.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("2024-05-06", reader.GetString(0));
            Assert.Equal("2024-05-06 07:08:09.123", reader.GetString(1));
            Assert.Equal("2024-05-06 07:08:09.1234567", reader.GetString(2));
            Assert.Equal("2024-05-06 07:08:00", reader.GetString(3));
            Assert.Equal("07:08:09.1234567", reader.GetString(4));
            Assert.True(await reader.ReadAsync(token));
            Assert.True(reader.IsDBNull(2));
            Assert.False(await reader.ReadAsync(token));
        }
        await using var export = await connection.BeginBinaryExportAsync(
            "COPY (SELECT d, dt, dt2, sdt, t FROM kb_native_temporal) TO STDOUT (FORMAT binary)", selectors, token);
        var row = await export.ReadRowAsync(token);
        Assert.NotNull(row);
        Assert.Equal(KingbaseDate.Parse("2024-05-06"), row![0]);
        Assert.Equal(datetime, row[1]);
        Assert.Equal(datetime2, row[2]);
        Assert.Equal(small, row[3]);
        Assert.Equal(clock, row[4]);
        var empty = await export.ReadRowAsync(token);
        Assert.NotNull(empty);
        Assert.All(empty!, value => Assert.Equal(DBNull.Value, value));
        Assert.Null(await export.ReadRowAsync(token));
    });

    [LiveTheory(true)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    public Task MySqlNativeTemporalsRoundTripThroughBinaryCopy(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = await Open(settings, token);
        await Execute(connection, "CREATE TEMPORARY TABLE kb_native_temporal(d sys.date, dt sys.datetime, " +
            "t sys.time, n sys.time, y sys.year)", token);
        KingbaseDbType[] selectors = [KingbaseDbType.MySqlDate, KingbaseDbType.MySqlDateTime,
            KingbaseDbType.MySqlTime, KingbaseDbType.MySqlTime, KingbaseDbType.MySqlYear];
        await using (var import = await connection.BeginBinaryImportAsync(
            "COPY kb_native_temporal(d, dt, t, n, y) FROM STDIN (FORMAT binary)", selectors, token))
        {
            await import.WriteRowAsync([new DateTime(2024, 5, 6), new DateTime(2024, 5, 6, 7, 8, 9),
                new TimeSpan(7, 8, 9), TimeSpan.FromHours(-1), 2024], token);
            await import.WriteRowAsync([null, null, null, null, null], token);
            Assert.Equal(2UL, await import.CompleteAsync(token));
        }
        await using (var select = new KingbaseCommand(
            "SELECT (d)::text, (dt)::text, (t)::text, (n)::text, (y)::text FROM kb_native_temporal", connection))
        {
            await using var reader = await select.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("2024-05-06", reader.GetString(0));
            Assert.Equal("2024-05-06 07:08:09", reader.GetString(1));
            Assert.Equal("07:08:09", reader.GetString(2));
            Assert.Equal("-01:00:00", reader.GetString(3));
            Assert.Equal("2024", reader.GetString(4));
            Assert.True(await reader.ReadAsync(token));
            Assert.True(reader.IsDBNull(4));
            Assert.False(await reader.ReadAsync(token));
        }
        await using var export = await connection.BeginBinaryExportAsync(
            "COPY (SELECT d, dt, t, n, y FROM kb_native_temporal) TO STDOUT (FORMAT binary)", selectors, token);
        var row = await export.ReadRowAsync(token);
        Assert.NotNull(row);
        Assert.Equal(KingbaseMySqlDate.Parse("2024-05-06"), row![0]);
        Assert.Equal(KingbaseMySqlDateTime.Parse("2024-05-06 07:08:09"), row[1]);
        Assert.Equal(new TimeSpan(7, 8, 9), row[2]);
        Assert.Equal(TimeSpan.FromHours(-1), row[3]);
        Assert.Equal(2024, row[4]);
        var empty = await export.ReadRowAsync(token);
        Assert.NotNull(empty);
        Assert.All(empty!, value => Assert.Equal(DBNull.Value, value));
        Assert.Null(await export.ReadRowAsync(token));
    });

    // mysql_timestamp's binary field is an explicit UTC instant; its text form remains the session calendar.
    [LiveTheory(true)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    public Task MySqlTimestampRoundTripsThroughBinaryCopyAsUtcInstant(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = await Open(settings, token);
        await Execute(connection, "CREATE TEMPORARY TABLE kb_mysql_timestamp(ts sys.timestamp(6))", token);
        KingbaseDbType[] selectors = [KingbaseDbType.MySqlTimestamp];
        var instant = KingbaseTimestampTz.Parse("2024-05-06 07:08:09.123456+00");
        await using (var import = await connection.BeginBinaryImportAsync(
            "COPY kb_mysql_timestamp(ts) FROM STDIN (FORMAT binary)", selectors, token))
        {
            await import.WriteRowAsync([instant], token);
            await import.WriteRowAsync([null], token);
            Assert.Equal(2UL, await import.CompleteAsync(token));
        }
        await using var export = await connection.BeginBinaryExportAsync(
            "COPY (SELECT ts FROM kb_mysql_timestamp) TO STDOUT (FORMAT binary)", selectors, token);
        var row = await export.ReadRowAsync(token);
        Assert.NotNull(row);
        Assert.Equal(instant, Assert.IsType<KingbaseTimestampTz>(row![0]));
        var empty = await export.ReadRowAsync(token);
        Assert.NotNull(empty);
        Assert.Equal(DBNull.Value, Assert.Single(empty!));
        Assert.Null(await export.ReadRowAsync(token));
    });

    static async Task Execute(KingbaseConnection connection, string sql, CancellationToken token)
    {
        await using var command = new KingbaseCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    static async Task<KingbaseConnection> Open(KingbaseConnectionStringBuilder settings, CancellationToken token)
    {
        var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        return connection;
    }
}
