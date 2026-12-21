using System.Globalization;
using System.Text;

namespace KingbaseConnector.Protocol;

// Binary result fields are converted to the text representation the existing codecs already own.
// Unsupported column types are left on the text result format; no unknown binary layout is guessed.
internal static class PgBinaryResultCodecs
{
    internal enum BinaryStreamKind { None, Utf8, Jsonb, Hex }
    const int MaxDepth = 32;
    const int MaxArrayElements = 1024 * 1024;
    const uint UnknownOid = 705;
    static readonly HashSet<string> Supported = new(StringComparer.Ordinal)
    {
        "bool", "int2", "int4", "int8", "oid", "xid", "cid", "float4", "float8", "text", "varchar", "bpchar", "name", "char",
        "bytea", "uuid", "numeric", "date", "time", "timetz", "timestamp", "timestamptz", "interval",
        "json", "jsonb", "bit", "varbit", "mysql_bit", "xml", "money", "binary", "varbinary", "sqlserver_money",
        "sqlserver_bit", "int16", "sbyte", "byte", "uint4", "uint8", "inet", "cidr", "macaddr", "macaddr8",
        "xid8", "jsonpath", "pg_lsn", "point", "line", "lseg", "box", "circle", "path", "polygon", "tsvector", "tsquery",
        "oracle_date", "sqlserver_date", "sqlserver_datetime", "sqlserver_datetime2", "sqlserver_smalldatetime",
        "sqlserver_time", "mysql_date", "mysql_datetime", "mysql_time", "mysql_timestamp", "mysql_year",
        "oracle_yminterval", "oracle_dsinterval"
    };

    static string? ScalarCodec(PgTypeCatalog catalog, PgTypeDescription type)
    {
        var codec = new PgTextCodecs(catalog).EffectiveCodec(type);
        return Supported.Contains(codec) ? codec : null;
    }

    internal static bool Supports(PgTypeCatalog catalog, uint oid, string? dateStyle = null, string? intervalStyle = null) =>
        SupportsCore(catalog, oid, 0, dateStyle, intervalStyle);

    internal static (BinaryStreamKind Kind, byte Prefix0, byte Prefix1) StreamKind(PgTypeCatalog catalog, uint oid)
    {
        if (!catalog.ByOid.TryGetValue(oid, out var type)) return (BinaryStreamKind.None, 0, 0);
        if (type.Kind == 'd') return StreamKind(catalog, type.BaseTypeOid);
        if (type.Kind is 'e' or 's') return (BinaryStreamKind.Utf8, 0, 0);
        if (type.Kind is 'c' or 'r' || type.Category == 'A') return (BinaryStreamKind.None, 0, 0);
        var codec = ScalarCodec(catalog, type);
        return codec switch
        {
            "text" or "varchar" or "bpchar" or "json" or "jsonpath" or "xml" or "name" or "char" => (BinaryStreamKind.Utf8, 0, 0),
            "jsonb" or "jsonpath" => (BinaryStreamKind.Jsonb, 0, 0),
            "bytea" => (BinaryStreamKind.Hex, (byte)'\\', (byte)'x'),
            "binary" or "varbinary" => (BinaryStreamKind.Hex, (byte)'0', (byte)'x'),
            _ => (BinaryStreamKind.None, 0, 0)
        };
    }

    static bool SupportsCore(PgTypeCatalog catalog, uint oid, int depth, string? dateStyle, string? intervalStyle)
    {
        if (depth > MaxDepth || !catalog.ByOid.TryGetValue(oid, out var type)) return false;
        if (type.Kind == 'd')
            return type.BaseTypeOid != 0 && SupportsCore(catalog, type.BaseTypeOid, depth + 1, dateStyle, intervalStyle);
        if (type.Kind is 'e' or 's') return true;
        if (type.Kind == 'c' || type.Kind == 'p' && (type.Name == "record" || oid == PgTextCodecs.RecordOid)) return true;
        if (type.Kind == 'r')
            return type.RangeSubtypeOid != 0 && SupportsCore(catalog, type.RangeSubtypeOid, depth + 1, dateStyle, intervalStyle);
        if (type.Kind == 'm')
        {
            var subtypeOid = MultirangeSubtypeOid(catalog, type);
            return subtypeOid != 0 && SupportsCore(catalog, subtypeOid, depth + 1, dateStyle, intervalStyle);
        }
        if (type.Category == 'A')
            return type.ElementTypeOid != 0 && SupportsCore(catalog, type.ElementTypeOid, depth + 1, dateStyle, intervalStyle);
        var codec = ScalarCodec(catalog, type);
        if (codec is null) return false;
        if (codec == "interval") return intervalStyle is "postgres" or "kingbase" or "iso_8601";
        if (codec is "date" or "timestamp" or "timestamptz") return IsIsoDateStyle(dateStyle);
        return true;
    }

    internal static string ToText(PgTypeCatalog catalog, uint oid, ReadOnlySpan<byte> bytes,
        string? dateStyle = null, string? intervalStyle = null) => ToTextCore(catalog, oid, bytes, 0, dateStyle, intervalStyle);

    static string ToTextCore(PgTypeCatalog catalog, uint oid, ReadOnlySpan<byte> bytes, int depth, string? dateStyle, string? intervalStyle)
    {
        if (oid == UnknownOid) return StrictText(bytes);
        if (depth > MaxDepth || !catalog.ByOid.TryGetValue(oid, out var type))
            throw new NotSupportedException("The binary PG result column type is not in the session catalog.");
        if (type.Kind == 'd')
        {
            if (type.BaseTypeOid == 0) throw Invalid();
            return ToTextCore(catalog, type.BaseTypeOid, bytes, depth + 1, dateStyle, intervalStyle);
        }
        if (type.Kind is 'e' or 's')
        {
            var label = StrictText(bytes);
            try { return new PgTextCodecs(catalog).Encode(oid, label) ?? throw Invalid(); }
            catch (Exception error) when (error is FormatException or ArgumentException or InvalidCastException or NotSupportedException)
            { throw Invalid(); }
        }
        if (type.Kind == 'c' || type.Kind == 'p' && (type.Name == "record" || oid == PgTextCodecs.RecordOid))
            return CompositeToText(catalog, bytes, depth, dateStyle, intervalStyle);
        if (type.Kind == 'r') return RangeToText(catalog, type, bytes, depth, dateStyle, intervalStyle);
        if (type.Kind == 'm') return MultirangeToText(catalog, type, bytes, depth, dateStyle, intervalStyle);
        if (type.Category == 'A')
            return IsVector(type) ? VectorToText(catalog, type, bytes, depth, dateStyle, intervalStyle)
                : ArrayToText(catalog, type, bytes, depth, dateStyle, intervalStyle);
        var codec = ScalarCodec(catalog, type) ?? throw new NotSupportedException("This binary PG result column type has no implemented decoder.");
        if (codec == "interval")
        {
            if (intervalStyle is not ("postgres" or "kingbase" or "iso_8601"))
                throw new NotSupportedException("Binary interval results require a supported IntervalStyle.");
            KingbaseInterval interval;
            try { interval = (KingbaseInterval)PgBinaryCopyCodec.Decode("interval", bytes.ToArray()); }
            catch (Exception error) when (error is IOException or FormatException or OverflowException or ArgumentException or InvalidCastException)
            { throw new IOException("Invalid binary PG result value."); }
            return FormatInterval(interval, intervalStyle);
        }
        object value;
        try { value = PgBinaryCopyCodec.Decode(codec, bytes.ToArray()); }
        catch (Exception error) when (error is IOException or FormatException or OverflowException or ArgumentException or InvalidCastException)
        { throw new IOException("Invalid binary PG result value."); }
        string? text;
        try { text = new PgTextCodecs(catalog).Encode(oid, value); }
        catch (Exception error) when (error is FormatException or OverflowException or ArgumentException or InvalidCastException or NotSupportedException)
        { throw new IOException("Invalid binary PG result value: " + error.Message); }
        return text ?? throw new IOException("Invalid binary PG result value.");
    }

    static string ArrayToText(PgTypeCatalog catalog, PgTypeDescription type, ReadOnlySpan<byte> bytes, int depth,
        string? dateStyle, string? intervalStyle)
    {
        if (bytes.Length < 12) throw Invalid();
        var dimensions = ReadInt32(bytes, 0);
        var hasNull = ReadInt32(bytes, 4);
        var elementOid = unchecked((uint)ReadInt32(bytes, 8));
        if (dimensions < 0 || dimensions > 6 || hasNull is not (0 or 1) || elementOid != type.ElementTypeOid) throw Invalid();
        if (dimensions == 0)
        {
            if (bytes.Length != 12) throw Invalid();
            return "{}";
        }
        if (bytes.Length < 12 + 8 * dimensions) throw Invalid();
        long total = 1;
        var lengths = new int[dimensions];
        var lowers = new int[dimensions];
        var hasBounds = false;
        for (var i = 0; i < dimensions; i++)
        {
            var length = ReadInt32(bytes, 12 + 8 * i);
            var bound = ReadInt32(bytes, 16 + 8 * i);
            if (length < 0) throw Invalid();
            lengths[i] = length; lowers[i] = bound;
            if (bound != 1) hasBounds = true;
            total *= length;
            if (total > MaxArrayElements) throw Invalid();
        }
        if (total == 0) return "{}";
        var offset = 12 + 8 * dimensions;
        var parts = new List<string>((int)total);
        for (var i = 0; i < total; i++)
        {
            if (offset + 4 > bytes.Length) throw Invalid();
            var length = ReadInt32(bytes, offset); offset += 4;
            if (length == -1)
            {
                if (hasNull == 0) throw Invalid();
                parts.Add("NULL");
                continue;
            }
            if (length < 0 || length > bytes.Length - offset) throw Invalid();
            var text = ToTextCore(catalog, elementOid, bytes.Slice(offset, length), depth + 1, dateStyle, intervalStyle);
            offset += length;
            parts.Add(QuoteArrayElement(text));
        }
        if (offset != bytes.Length) throw Invalid();
        var index = 0;
        var body = FormatArray(parts, lengths, 0, ref index);
        if (!hasBounds) return body;
        var prefix = new StringBuilder();
        for (var i = 0; i < dimensions; i++)
        {
            var upper = (long)lowers[i] + lengths[i] - 1;
            if (upper is < int.MinValue or > int.MaxValue) throw Invalid();
            prefix.Append('[').Append(lowers[i].ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(((int)upper).ToString(CultureInfo.InvariantCulture)).Append(']');
        }
        return prefix.Append('=').Append(body).ToString();
    }

    static string FormatArray(List<string> parts, int[] lengths, int dimension, ref int index)
    {
        var builder = new StringBuilder().Append('{');
        for (var i = 0; i < lengths[dimension]; i++)
        {
            if (i > 0) builder.Append(',');
            if (dimension == lengths.Length - 1) builder.Append(parts[index++]);
            else builder.Append(FormatArray(parts, lengths, dimension + 1, ref index));
        }
        return builder.Append('}').ToString();
    }

    static bool IsVector(PgTypeDescription type) =>
        type.Kind == 'b' && type.Namespace == "pg_catalog" && type.Name is "int2vector" or "oidvector";

    static string VectorToText(PgTypeCatalog catalog, PgTypeDescription type, ReadOnlySpan<byte> bytes, int depth,
        string? dateStyle, string? intervalStyle)
    {
        if (bytes.Length < 20) throw Invalid();
        var dimensions = ReadInt32(bytes, 0);
        var hasNull = ReadInt32(bytes, 4);
        var elementOid = unchecked((uint)ReadInt32(bytes, 8));
        if (dimensions != 1 || hasNull != 0 || elementOid != type.ElementTypeOid) throw Invalid();
        var length = ReadInt32(bytes, 12);
        if (length < 0 || length > MaxArrayElements) throw Invalid();
        var offset = 20;
        var parts = new List<string>(length);
        for (var i = 0; i < length; i++)
        {
            if (offset + 4 > bytes.Length) throw Invalid();
            var size = ReadInt32(bytes, offset); offset += 4;
            if (size < 0 || size > bytes.Length - offset) throw Invalid();
            parts.Add(ToTextCore(catalog, elementOid, bytes.Slice(offset, size), depth + 1, dateStyle, intervalStyle));
            offset += size;
        }
        if (offset != bytes.Length) throw Invalid();
        return string.Join(" ", parts);
    }

    static string CompositeToText(PgTypeCatalog catalog, ReadOnlySpan<byte> bytes, int depth, string? dateStyle, string? intervalStyle)
    {
        if (bytes.Length < 4) throw Invalid();
        var count = ReadInt32(bytes, 0);
        if (count < 0 || count > 1024) throw Invalid();
        var offset = 4;
        var parts = new string[count];
        for (var i = 0; i < count; i++)
        {
            if (offset + 8 > bytes.Length) throw Invalid();
            var fieldOid = unchecked((uint)ReadInt32(bytes, offset));
            var length = ReadInt32(bytes, offset + 4);
            offset += 8;
            if (length == -1) { parts[i] = ""; continue; }
            if (length < 0 || length > bytes.Length - offset) throw Invalid();
            var text = ToTextCore(catalog, fieldOid, bytes.Slice(offset, length), depth + 1, dateStyle, intervalStyle);
            offset += length;
            parts[i] = QuoteCompositeField(text);
        }
        if (offset != bytes.Length) throw Invalid();
        return "(" + string.Join(",", parts) + ")";
    }

    static string RangeToText(PgTypeCatalog catalog, PgTypeDescription type, ReadOnlySpan<byte> bytes, int depth,
        string? dateStyle, string? intervalStyle)
    {
        if (bytes.Length < 1) throw Invalid();
        var flags = bytes[0];
        if ((flags & 0x01) != 0)
        {
            if (bytes.Length != 1) throw Invalid();
            return "empty";
        }
        if ((flags & 0x80) != 0) throw new NotSupportedException("A multirange binary value is unsupported.");
        if ((flags & 0x20) != 0 || (flags & 0x40) != 0 || (flags & ~0x1F) != 0) throw Invalid();
        var subtypeOid = type.Kind == 'm' ? MultirangeSubtypeOid(catalog, type) : type.RangeSubtypeOid;
        if (subtypeOid == 0) throw new NotSupportedException("The range subtype is not in the session catalog.");
        var offset = 1;
        string? lower = null, upper = null;
        if ((flags & 0x08) == 0) lower = ReadRangeBound(catalog, subtypeOid, bytes, ref offset, depth, dateStyle, intervalStyle);
        if ((flags & 0x10) == 0) upper = ReadRangeBound(catalog, subtypeOid, bytes, ref offset, depth, dateStyle, intervalStyle);
        if (offset != bytes.Length) throw Invalid();
        var text = new StringBuilder();
        text.Append((flags & 0x02) != 0 ? '[' : '(');
        if (lower is not null) text.Append(QuoteRangeBound(lower));
        text.Append(',');
        if (upper is not null) text.Append(QuoteRangeBound(upper));
        text.Append((flags & 0x04) != 0 ? ']' : ')');
        return text.ToString();
    }

    static uint MultirangeSubtypeOid(PgTypeCatalog catalog, PgTypeDescription type)
    {
        if (type.RangeSubtypeOid != 0) return type.RangeSubtypeOid;
        const string suffix = "multirange";
        if (!type.Name.EndsWith(suffix, StringComparison.Ordinal)) return 0;
        var prefix = type.Name.Substring(0, type.Name.Length - suffix.Length);
        return catalog.ByName.TryGetValue(type.Namespace + "." + prefix, out var subtype) ? subtype.Oid : 0;
    }

    static string MultirangeToText(PgTypeCatalog catalog, PgTypeDescription type, ReadOnlySpan<byte> bytes, int depth,
        string? dateStyle, string? intervalStyle)
    {
        if (bytes.Length < 4) throw Invalid();
        var count = ReadInt32(bytes, 0);
        if (count < 0 || count > MaxArrayElements) throw Invalid();
        var offset = 4; var parts = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            if (offset + 4 > bytes.Length) throw Invalid();
            var length = ReadInt32(bytes, offset); offset += 4;
            if (length < 0 || length > bytes.Length - offset) throw Invalid();
            parts.Add(RangeToText(catalog, type, bytes.Slice(offset, length), depth + 1, dateStyle, intervalStyle));
            offset += length;
        }
        if (offset != bytes.Length) throw Invalid();
        return "{" + string.Join(",", parts) + "}";
    }

    static string ReadRangeBound(PgTypeCatalog catalog, uint subtypeOid, ReadOnlySpan<byte> bytes, ref int offset, int depth,
        string? dateStyle, string? intervalStyle)
    {
        if (offset + 4 > bytes.Length) throw Invalid();
        var length = ReadInt32(bytes, offset); offset += 4;
        if (length < 0 || length > bytes.Length - offset) throw Invalid();
        var text = ToTextCore(catalog, subtypeOid, bytes.Slice(offset, length), depth + 1, dateStyle, intervalStyle);
        offset += length;
        return text;
    }

    static string QuoteArrayElement(string text)
    {
        var quoted = new StringBuilder(text.Length + 2).Append('"');
        foreach (var c in text)
        {
            if (c is '"' or '\\') quoted.Append('\\');
            quoted.Append(c);
        }
        return quoted.Append('"').ToString();
    }

    static string QuoteCompositeField(string text)
    {
        var quoted = new StringBuilder(text.Length + 2).Append('"');
        foreach (var c in text)
        {
            if (c is '"' or '\\') quoted.Append(c);
            quoted.Append(c);
        }
        return quoted.Append('"').ToString();
    }

    static string QuoteRangeBound(string text)
    {
        var quoted = new StringBuilder(text.Length + 2).Append('"');
        foreach (var c in text)
        {
            if (c is '"' or '\\') quoted.Append(c);
            quoted.Append(c);
        }
        return quoted.Append('"').ToString();
    }

    static bool IsIsoDateStyle(string? style) => style is "ISO, MDY" or "ISO, DMY" or "ISO, YMD";

    static string FormatInterval(KingbaseInterval value, string style)
    {
        if (style == "iso_8601") return value.ToString();
        if (value == default) return "00:00:00";
        var text = new StringBuilder();
        if (value.Months != 0) text.Append(value.Months.ToString(CultureInfo.InvariantCulture)).Append(" mons");
        if (value.Days != 0)
        {
            if (text.Length > 0) text.Append(' ');
            text.Append(value.Days.ToString(CultureInfo.InvariantCulture)).Append(" days");
        }
        if (value.Microseconds != 0)
        {
            if (text.Length > 0) text.Append(' ');
            text.Append(FormatClock(value.Microseconds));
        }
        return text.Length == 0 ? "00:00:00" : text.ToString();
    }

    static string FormatClock(long microseconds)
    {
        var negative = microseconds < 0;
        var magnitude = negative ? (ulong)(-(microseconds + 1)) + 1 : (ulong)microseconds;
        var hours = magnitude / 3600000000UL;
        var minutes = magnitude / 60000000UL % 60;
        var remainder = magnitude % 60000000UL;
        var seconds = remainder / 1000000UL;
        var fraction = remainder % 1000000UL;
        var text = new StringBuilder(negative ? 16 : 15);
        if (negative) text.Append('-');
        text.Append(hours.ToString("00", CultureInfo.InvariantCulture)).Append(':')
            .Append(minutes.ToString("00", CultureInfo.InvariantCulture)).Append(':')
            .Append(seconds.ToString("00", CultureInfo.InvariantCulture));
        if (fraction != 0)
            text.Append('.').Append(fraction.ToString("000000", CultureInfo.InvariantCulture).TrimEnd('0'));
        return text.ToString();
    }

    static string StrictText(ReadOnlySpan<byte> bytes)
    {
        string text;
        try { text = PgBinary.Utf8.GetString(bytes.ToArray()); }
        catch (DecoderFallbackException) { throw Invalid(); }
        return text.IndexOf('\0') >= 0 ? throw Invalid() : text;
    }

    static int ReadInt32(ReadOnlySpan<byte> bytes, int offset) =>
        (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];

    static IOException Invalid() => new("Invalid binary PG result value.");
}
