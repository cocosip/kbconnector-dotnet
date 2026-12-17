namespace KingbaseConnector.Protocol;

internal static class PgBinaryCopyTemporal
{
    const long MicrosecondsPerDay = 86400000000;
    const long MinDay = -2451545;
    const long DateEndDay = 2145031949;
    const long TimestampEndDay = 106751983;

    internal static bool Supports(string name) => name is "date" or "time" or "timetz" or "timestamp" or "timestamptz" or "interval" or
        "oracle_date" or "sqlserver_date" or "sqlserver_datetime" or "sqlserver_datetime2" or "sqlserver_smalldatetime" or
        "sqlserver_time" or "mysql_date" or "mysql_datetime" or "mysql_timestamp" or "mysql_time" or "mysql_year";
    // The native calendar types share the PG epoch: 2000-01-01 for days and microseconds. SQL Server TIME carries 100 ns
    // ticks below one day, MySQL TIME carries signed microseconds as a duration, and YEAR is a native int4 domain.

    internal static byte[] Encode(string name, object value, int budget)
    {
        var length = Size(name);
        if (length > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        var bytes = new byte[length];
        switch (name)
        {
            case "date":
                var date = value switch {
                    KingbaseDate exact => exact, DateTime clr => KingbaseDate.FromDateTime(clr),
#if NET6_0_OR_GREATER
                    DateOnly only => KingbaseDate.FromDateOnly(only),
#endif
                    _ => throw WrongInput() };
                var day = !date.IsFinite ? date == KingbaseDate.PositiveInfinity ? int.MaxValue : int.MinValue : CheckedDay(date, DateEndDay);
                PgBinary.WriteInt32(bytes, 0, (int)day); break;
            case "time": WriteInt64(bytes, 0, Time(value).Ticks / 10); break;
            case "timetz":
                if (value is not KingbaseTimeTz timeTz) throw WrongInput();
                WriteInt64(bytes, 0, timeTz.Time.Ticks / 10);
                PgBinary.WriteInt32(bytes, 8, -(int)(timeTz.Offset.Ticks / TimeSpan.TicksPerSecond)); break;
            case "timestamp":
                WriteInt64(bytes, 0, Timestamp(value is KingbaseTimestamp timestamp ? timestamp : value is DateTime clrTimestamp ? KingbaseTimestamp.FromDateTime(clrTimestamp) : throw WrongInput())); break;
            case "timestamptz" or "mysql_timestamp":
                // Both binary fields carry an explicit UTC instant; mysql_timestamp's text form is session wall-clock.
                var instant = value switch { KingbaseTimestampTz exact => exact, DateTime clr => KingbaseTimestampTz.FromDateTime(clr),
                    DateTimeOffset offset => KingbaseTimestampTz.FromDateTimeOffset(offset), _ => throw WrongInput() };
                WriteInt64(bytes, 0, Timestamp(instant.UtcValue)); break;
            case "interval":
                var interval = value is KingbaseInterval exactInterval ? exactInterval : value is TimeSpan duration ? KingbaseInterval.FromTimeSpan(duration) : throw WrongInput();
                WriteInt64(bytes, 0, interval.Microseconds); PgBinary.WriteInt32(bytes, 8, interval.Days); PgBinary.WriteInt32(bytes, 12, interval.Months); break;
            case "oracle_date":
                WriteInt64(bytes, 0, Timestamp(KingbaseTimestamp.FromDateTime((DateTime)PgNativeTemporalText.Normalize(name, value)))); break;
            case "sqlserver_date":
                PgBinary.WriteInt32(bytes, 0, (int)CheckedDay(KingbaseDate.FromDateTime((DateTime)PgNativeTemporalText.Normalize(name, value)), DateEndDay)); break;
            case "mysql_date":
                PgBinary.WriteInt32(bytes, 0, (int)CheckedDay(KingbaseDate.FromDateTime((DateTime)PgNativeTemporalText.Normalize(name, value)), DateEndDay)); break;
            case "sqlserver_datetime2":
                // datetime2 keeps 100 ns ticks from the same epoch; the other native calendars carry microseconds.
                WriteInt64(bytes, 0, EpochTicks((DateTime)PgNativeTemporalText.Normalize(name, value))); break;
            case "sqlserver_datetime" or "sqlserver_smalldatetime" or "mysql_datetime":
                var calendar = (DateTime)PgNativeTemporalText.Normalize(name, value);
                if (calendar.Ticks % 10 != 0) calendar = new DateTime(calendar.Ticks - calendar.Ticks % 10, calendar.Kind);
                WriteInt64(bytes, 0, Timestamp(KingbaseTimestamp.FromDateTime(calendar))); break;
            case "sqlserver_time":
                WriteInt64(bytes, 0, ((TimeSpan)PgNativeTemporalText.Normalize(name, value)).Ticks); break;
            case "mysql_time":
                WriteInt64(bytes, 0, ((TimeSpan)PgNativeTemporalText.Normalize(name, value)).Ticks / 10); break;
            case "mysql_year":
                PgBinary.WriteInt32(bytes, 0, (int)PgNativeTemporalText.Normalize(name, value)); break;
            default: throw WrongInput();
        }
        return bytes;
    }

    internal static object Decode(string name, byte[] bytes)
    {
        if (bytes.Length != Size(name)) throw Invalid();
        switch (name)
        {
            case "date":
                var day = PgBinary.ReadInt32(bytes, 0);
                if (day == int.MaxValue) return KingbaseDate.PositiveInfinity;
                if (day == int.MinValue) return KingbaseDate.NegativeInfinity;
                if (day < MinDay || day >= DateEndDay) throw Invalid();
                return Date(day);
            case "time": return ReadTime(bytes);
            case "timetz":
                var secondsWest = PgBinary.ReadInt32(bytes, 8);
                if (secondsWest is <= -57600 or >= 57600) throw Invalid();
                return new KingbaseTimeTz(ReadTime(bytes), TimeSpan.FromTicks(-(long)secondsWest * TimeSpan.TicksPerSecond));
            case "timestamp": return ReadTimestamp(bytes);
            case "timestamptz" or "mysql_timestamp": return new KingbaseTimestampTz(ReadTimestamp(bytes));
            case "interval": return new KingbaseInterval(PgBinary.ReadInt32(bytes, 12), PgBinary.ReadInt32(bytes, 8), ReadInt64(bytes));
            case "oracle_date":
                var oracle = ReadTimestamp(bytes);
                if (!oracle.IsFinite || oracle.Time.Ticks % TimeSpan.TicksPerSecond != 0) throw Invalid();
                return oracle;
            case "sqlserver_date": return Date(ValidDay(PgBinary.ReadInt32(bytes, 0)));
            case "mysql_date":
                var mysqlDate = Date(ValidDay(PgBinary.ReadInt32(bytes, 0))).ToDateTime();
                try { return KingbaseMySqlDate.FromDateTime(mysqlDate); }
                catch (Exception error) when (error is ArgumentException or ArgumentOutOfRangeException) { throw Invalid(); }
            case "mysql_datetime":
                var mysqlCalendar = ReadTimestamp(bytes);
                if (!mysqlCalendar.IsFinite) throw Invalid();
                try { return KingbaseMySqlDateTime.FromDateTime(mysqlCalendar.ToDateTime()); }
                catch (Exception error) when (error is ArgumentException or ArgumentOutOfRangeException) { throw Invalid(); }
            case "sqlserver_datetime2":
                var wideTicks = ReadInt64(bytes);
                var wideDay = Floor(wideTicks, TimeSpan.TicksPerDay);
                if (wideDay < MinDay || wideDay >= TimestampEndDay) throw Invalid();
                try { return new DateTime(Date(wideDay).ToDateTime().Ticks + (wideTicks - wideDay * TimeSpan.TicksPerDay), DateTimeKind.Unspecified); }
                catch (Exception error) when (error is ArgumentException or ArgumentOutOfRangeException) { throw Invalid(); }
            case "sqlserver_datetime" or "sqlserver_smalldatetime":
                var calendar = ReadTimestamp(bytes);
                if (!calendar.IsFinite) throw Invalid();
                DateTime clr;
                try { clr = calendar.ToDateTime(); }
                catch (Exception error) when (error is ArgumentException or ArgumentOutOfRangeException) { throw Invalid(); }
                PgNativeTemporalText.ValidateCalendar(name, clr); return clr;
            case "sqlserver_time":
                var clock = ReadInt64(bytes);
                if (clock < 0 || clock >= TimeSpan.TicksPerDay) throw Invalid();
                return TimeSpan.FromTicks(clock);
            case "mysql_time":
                var duration = ReadInt64(bytes);
                if (duration < -PgNativeTemporalText.MySqlTimeLimit / 10 || duration > PgNativeTemporalText.MySqlTimeLimit / 10) throw Invalid();
                return TimeSpan.FromTicks(duration * 10);
            case "mysql_year":
                var year = PgBinary.ReadInt32(bytes, 0);
                if (year != 0 && (year < 1901 || year > 2155)) throw Invalid();
                return year;
            default: throw Invalid();
        }
    }

    static int Size(string name) => name switch
    {
        "date" or "sqlserver_date" or "mysql_date" or "mysql_year" => 4, "timetz" => 12, "interval" => 16, _ => 8
    };
    static int ValidDay(int day) { if (day < MinDay || day >= DateEndDay) throw Invalid(); return day; }
    static TimeSpan Time(object value)
    {
        var time = value switch { TimeSpan exact => exact,
#if NET6_0_OR_GREATER
            TimeOnly only => only.ToTimeSpan(),
#endif
            _ => throw WrongInput() };
        PgTimeText.Validate(time, nameof(value)); return time;
    }
    static TimeSpan ReadTime(byte[] bytes)
    {
        var micros = ReadInt64(bytes);
        if (micros < 0 || micros > MicrosecondsPerDay) throw Invalid();
        return TimeSpan.FromTicks(micros * 10);
    }
    static long Timestamp(KingbaseTimestamp timestamp) => !timestamp.IsFinite ? timestamp == KingbaseTimestamp.PositiveInfinity ? long.MaxValue : long.MinValue :
        CheckedDay(timestamp.Date, TimestampEndDay) * MicrosecondsPerDay + timestamp.Time.Ticks / 10;
    static long EpochTicks(DateTime value) => CheckedDay(KingbaseDate.FromDateTime(value.Date), TimestampEndDay) * TimeSpan.TicksPerDay + value.TimeOfDay.Ticks;
    static KingbaseTimestamp ReadTimestamp(byte[] bytes)
    {
        var micros = ReadInt64(bytes);
        if (micros == long.MaxValue) return KingbaseTimestamp.PositiveInfinity;
        if (micros == long.MinValue) return KingbaseTimestamp.NegativeInfinity;
        if (micros < MinDay * MicrosecondsPerDay || micros >= TimestampEndDay * MicrosecondsPerDay) throw Invalid();
        var day = Floor(micros, MicrosecondsPerDay);
        return new KingbaseTimestamp(Date(day), TimeSpan.FromTicks((micros - day * MicrosecondsPerDay) * 10));
    }
    static long CheckedDay(KingbaseDate date, long end)
    {
        var year = date.Year < 0 ? date.Year + 1 : date.Year;
        var day = StartOfYear(year) - 730119 + date.Day - 1;
        for (var month = 1; month < date.Month; month++) day += MonthDays(year, month);
        if (day < MinDay || day >= end) throw new ArgumentOutOfRangeException(nameof(date), "The date exceeds the PG binary type range.");
        return day;
    }
    static KingbaseDate Date(long day)
    {
        var absolute = day + 730119; var lower = -9999998; var upper = 10000000;
        while (lower + 1 < upper) { var middle = lower + (upper - lower) / 2; if (StartOfYear(middle) <= absolute) lower = middle; else upper = middle; }
        var remaining = absolute - StartOfYear(lower); var month = 1;
        while (remaining >= MonthDays(lower, month)) { remaining -= MonthDays(lower, month); month++; }
        return new KingbaseDate(lower <= 0 ? lower - 1 : lower, month, (int)remaining + 1);
    }
    static long StartOfYear(int year) { var y = (long)year - 1; return 365 * y + Floor(y, 4) - Floor(y, 100) + Floor(y, 400); }
    static int MonthDays(int year, int month) => month == 2 ? year % 4 == 0 && (year % 100 != 0 || year % 400 == 0) ? 29 : 28 : month is 4 or 6 or 9 or 11 ? 30 : 31;
    static long Floor(long value, long divisor) => value / divisor - (value % divisor < 0 ? 1 : 0);
    static long ReadInt64(byte[] bytes) { ulong value = 0; for (var i = 0; i < 8; i++) value = value << 8 | bytes[i]; return (long)value; }
    static void WriteInt64(byte[] bytes, int offset, long value) { for (var i = 7; i >= 0; i--) { bytes[offset + i] = (byte)value; value >>= 8; } }
    static InvalidCastException WrongInput() => new("Binary temporal COPY requires an exact supported CLR or provider value.");
    static IOException Invalid() => new("Invalid binary COPY temporal value.");
}
