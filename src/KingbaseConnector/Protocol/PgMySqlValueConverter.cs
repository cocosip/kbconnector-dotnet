using System.Globalization;
using System.Text;

namespace KingbaseConnector.Protocol;

/// <summary>Converts raw MySQL text-protocol field bytes to the CLR type selected by the column metadata.</summary>
internal static class PgMySqlValueConverter
{
    internal static object? Convert(PgMySqlColumn column, byte[]? raw)
    {
        if (column is null) throw new ArgumentNullException(nameof(column));
        if (raw is null) return null;
        var type = PgMySqlTypeMap.GetClrType(column);
        if (type == typeof(byte[])) return raw;
        if (column.TypeCode == 16) return ParseBit(raw);
        var text = Encoding.UTF8.GetString(raw);
        try
        {
            if (type == typeof(sbyte)) return sbyte.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            if (type == typeof(byte)) return byte.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
            if (type == typeof(short)) return short.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            if (type == typeof(ushort)) return ushort.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
            if (type == typeof(int)) return int.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            if (type == typeof(uint)) return uint.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
            if (type == typeof(long)) return long.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            if (type == typeof(ulong)) return ulong.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
            if (type == typeof(decimal)) return decimal.Parse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture);
            if (type == typeof(float)) return float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (type == typeof(double)) return double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (type == typeof(DateTime))
                return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
                    ? value : throw new FormatException("Invalid MySQL temporal value.");
            if (type == typeof(TimeSpan)) return ParseTime(text);
            if (typeof(object) == type) throw new FormatException("MySQL NULL columns have no non-null value.");
            return text;
        }
        catch (OverflowException error) { throw new FormatException("MySQL value is outside the target type range.", error); }
    }

    static ulong ParseBit(byte[] raw)
    {
        if (raw.Length > 8) throw new FormatException("MySQL BIT value exceeds 64 bits.");
        ulong value = 0;
        for (var i = 0; i < raw.Length; i++) value = (value << 8) | raw[i];
        return value;
    }

    static TimeSpan ParseTime(string text)
    {
        var negative = text.Length > 0 && text[0] == '-';
        if (negative) text = text.Substring(1);
        var parts = text.Split(':');
        if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length != 2 || parts[2].Length < 2)
            throw new FormatException("Invalid MySQL TIME value.");
        if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hours) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) ||
            minutes is < 0 or > 59) throw new FormatException("Invalid MySQL TIME value.");
        var secondsPart = parts[2];
        var dot = secondsPart.IndexOf('.');
        var secondsText = dot < 0 ? secondsPart : secondsPart.Substring(0, dot);
        var fractionText = dot < 0 ? "" : secondsPart.Substring(dot + 1);
        if (!int.TryParse(secondsText, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds is < 0 or > 59 ||
            fractionText.Length > 7 || fractionText.Any(c => c is < '0' or > '9'))
            throw new FormatException("Invalid MySQL TIME value.");
        var fraction = fractionText.Length == 0 ? 0 : int.Parse(fractionText.PadRight(7, '0'), NumberStyles.None, CultureInfo.InvariantCulture);
        var value = new TimeSpan(checked(hours * TimeSpan.TicksPerHour + minutes * TimeSpan.TicksPerMinute +
            seconds * TimeSpan.TicksPerSecond + fraction));
        if (negative && value != TimeSpan.Zero) value = -value;
        return value;
    }
}
