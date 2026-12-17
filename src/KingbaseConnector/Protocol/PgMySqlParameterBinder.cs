using System.Globalization;
using System.Text;

namespace KingbaseConnector.Protocol;

internal sealed class PgMySqlPreparedCommand
{
    internal PgMySqlPreparedCommand(string sql, IReadOnlyList<KingbaseParameter> parameters)
    { Sql = sql; Parameters = parameters; }
    internal string Sql { get; }
    internal IReadOnlyList<KingbaseParameter> Parameters { get; }
}

/// <summary>Binds Kingbase parameters into a native MySQL text command using quoted MySQL literals.</summary>
internal static class PgMySqlParameterBinder
{
    internal static string Bind(string sql, KingbaseParameterCollection parameters) =>
        BindCore(sql, parameters, placeholders: false, bound: null);

    internal static string PreparePlaceholders(string sql, KingbaseParameterCollection parameters) =>
        Prepare(sql, parameters).Sql;

    internal static PgMySqlPreparedCommand Prepare(string sql, KingbaseParameterCollection parameters)
    {
        var bound = new List<KingbaseParameter>();
        var text = BindCore(sql, parameters, placeholders: true, bound);
        return new PgMySqlPreparedCommand(text, bound);
    }

    static string BindCore(string sql, KingbaseParameterCollection parameters, bool placeholders, List<KingbaseParameter>? bound)
    {
        if (sql is null) throw new ArgumentNullException(nameof(sql));
        if (parameters is null) throw new ArgumentNullException(nameof(parameters));
        if (parameters.Count == 0) return sql;
        var ordered = new List<KingbaseParameter>(parameters.Count);
        var byName = new Dictionary<string, KingbaseParameter>(StringComparer.OrdinalIgnoreCase);
        foreach (KingbaseParameter parameter in parameters)
        {
            ordered.Add(parameter);
            var name = (parameter.ParameterName ?? "").TrimStart(':', '@');
            if (name.Length == 0) continue;
            if (byName.ContainsKey(name)) throw new InvalidOperationException($"Duplicate MySQL parameter name '{name}'.");
            byName.Add(name, parameter);
        }
        var used = new HashSet<KingbaseParameter>();
        var text = new StringBuilder(sql.Length + 16);
        var position = 0;
        for (var index = 0; index < sql.Length;)
        {
            var c = sql[index];
            if (c is '\'' or '"' or '`')
            {
                var quote = c;
                text.Append(c); index++;
                while (index < sql.Length)
                {
                    var current = sql[index];
                    text.Append(current); index++;
                    if (current == '\\' && index < sql.Length) { text.Append(sql[index]); index++; continue; }
                    if (current == quote)
                    {
                        if (index < sql.Length && sql[index] == quote) { text.Append(sql[index]); index++; continue; }
                        break;
                    }
                }
                continue;
            }
            if (c == '-' && index + 1 < sql.Length && sql[index + 1] == '-' &&
                (index + 2 == sql.Length || char.IsWhiteSpace(sql[index + 2])))
            {
                var end = sql.IndexOf('\n', index);
                if (end < 0) end = sql.Length - 1;
                text.Append(sql, index, end - index + 1); index = end + 1; continue;
            }
            if (c == '#')
            {
                var end = sql.IndexOf('\n', index);
                if (end < 0) end = sql.Length - 1;
                text.Append(sql, index, end - index + 1); index = end + 1; continue;
            }
            if (c == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                var end = sql.IndexOf("*/", index + 2, StringComparison.Ordinal);
                if (end < 0) throw new InvalidOperationException("Unterminated MySQL block comment.");
                text.Append(sql, index, end + 2 - index); index = end + 2; continue;
            }
            if (c == '?')
            {
                if (position >= ordered.Count)
                    throw new InvalidOperationException("MySQL command has more '?' placeholders than parameters.");
                var parameter = ordered[position++];
                used.Add(parameter);
                bound?.Add(parameter);
                text.Append(placeholders ? "?" : Format(parameter.Value)); index++; continue;
            }
            if (c == ':' && index + 1 < sql.Length && (char.IsLetter(sql[index + 1]) || sql[index + 1] == '_'))
            {
                var start = index + 1;
                var end = start;
                while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_')) end++;
                var name = sql.Substring(start, end - start);
                if (!byName.TryGetValue(name, out var parameter))
                    throw new InvalidOperationException($"No MySQL parameter named '{name}' was supplied.");
                used.Add(parameter);
                bound?.Add(parameter);
                text.Append(placeholders ? "?" : Format(parameter.Value)); index = end; continue;
            }
            text.Append(c); index++;
        }
        foreach (var parameter in ordered)
            if (!used.Contains(parameter))
                throw new InvalidOperationException($"MySQL parameter '{parameter.ParameterName}' is not used by the command.");
        return text.ToString();
    }

    internal static string Format(object? value)
    {
        if (value is null || value is DBNull) return "NULL";
        switch (value)
        {
            case string text: return Quote(text);
            case char character: return Quote(character.ToString());
            case bool boolean: return boolean ? "1" : "0";
            case byte[] bytes:
            {
                var hex = new StringBuilder(bytes.Length * 2 + 3).Append("X'");
                foreach (var b in bytes) hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return hex.Append('\'').ToString();
            }
            case Guid guid: return "'" + guid.ToString("D") + "'";
            case DateTime dateTime: return "'" + dateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "'";
            case TimeSpan interval: return "'" + FormatTime(interval) + "'";
            case float single: return single.ToString("R", CultureInfo.InvariantCulture);
            case double number: return number.ToString("R", CultureInfo.InvariantCulture);
            case decimal money: return money.ToString(CultureInfo.InvariantCulture);
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";
            case KingbaseNumeric numeric: return numeric.ToString();
            case KingbaseDate or KingbaseTimestamp or KingbaseTimestampTz or KingbaseTimeTz or KingbaseInterval or
                KingbaseInet or KingbaseMacAddress or KingbaseRange:
                return Quote(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
            default:
                return value is IFormattable formattable
                    ? Quote(formattable.ToString(null, CultureInfo.InvariantCulture) ?? "")
                    : Quote(value.ToString() ?? "");
        }
    }

    static string Quote(string text)
    {
        var escaped = new StringBuilder(text.Length + 2).Append('\'');
        foreach (var c in text)
        {
            switch (c)
            {
                case '\\': escaped.Append("\\\\"); break;
                case '\'': escaped.Append("\\'"); break;
                case '\0': escaped.Append("\\0"); break;
                case '\n': escaped.Append("\\n"); break;
                case '\r': escaped.Append("\\r"); break;
                case '\u001a': escaped.Append("\\Z"); break;
                default: escaped.Append(c); break;
            }
        }
        return escaped.Append('\'').ToString();
    }

    static string FormatTime(TimeSpan value)
    {
        var negative = value < TimeSpan.Zero;
        var ticks = negative ? -value.Ticks : value.Ticks;
        var hours = ticks / TimeSpan.TicksPerHour;
        ticks %= TimeSpan.TicksPerHour;
        var minutes = ticks / TimeSpan.TicksPerMinute;
        ticks %= TimeSpan.TicksPerMinute;
        var seconds = ticks / TimeSpan.TicksPerSecond;
        ticks %= TimeSpan.TicksPerSecond;
        var text = (negative ? "-" : "") + hours.ToString("00", CultureInfo.InvariantCulture) + ":" +
            minutes.ToString("00", CultureInfo.InvariantCulture) + ":" + seconds.ToString("00", CultureInfo.InvariantCulture);
        if (ticks != 0) text += "." + ticks.ToString("0000000", CultureInfo.InvariantCulture).TrimEnd('0');
        return text;
    }
}
