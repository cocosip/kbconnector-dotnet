using System.Collections;
using System.Numerics;
using System.Text;

namespace KingbaseConnector.Protocol;

internal static class PgBinaryCopyCodec
{
    internal const int MaxRowBytes = 1024 * 1024;
    internal static string[] Resolve(PgTypeCatalog catalog, IReadOnlyList<KingbaseDbType> selectors)
    {
        if (selectors is null) throw new ArgumentNullException(nameof(selectors));
        if (selectors.Count > 1024) throw new ArgumentException("Binary COPY supports at most 1024 columns.", nameof(selectors));
        var layouts = new PgTextCodecs(catalog);
        var names = new string[selectors.Count];
        for (var index = 0; index < selectors.Count; index++)
        {
            if (selectors[index] is KingbaseDbType.Blob or KingbaseDbType.Clob or KingbaseDbType.NClob)
            {
                var selector = selectors[index];
                var lobName = selector == KingbaseDbType.Blob ? "blob" : selector == KingbaseDbType.Clob ? "clob" : "nclob";
                var layout = selector == KingbaseDbType.Blob ? "bytea" : "text";
                PgTypeDescription? lob = null;
                foreach (var schema in new[] { "pg_catalog.", "sys." })
                    if (catalog.ByName.TryGetValue(schema + lobName, out var candidate) && candidate.CodecName == layout)
                    { lob = candidate; break; }
                if (lob is null || lob.ElementTypeOid != 0 || lob.Kind != 'd' || lob.BaseTypeOid == 0)
                    throw new NotSupportedException("The binary COPY base type is unavailable in the actual catalog.");
                layouts.GetFieldType(lob.Oid);
                names[index] = layout;
                continue;
            }
            var (key, name) = Selector(selectors[index]);
            // Binary COPY takes base scalar types only, so their own catalog row must not expose an element type.
            // sys.binary/sys.varbinary are native varlena types with the same field layout as bytea.
            // Oracle DATE and MySQL YEAR are native domains, so their own row is accepted with its validated base link.
            // Network types are dynamic pg_catalog base rows whose stored text codec is the explicit string placeholder.
            var network = name is "inet" or "cidr" or "macaddr" or "macaddr8";
            if (!catalog.ByName.TryGetValue(key, out var type) || type.ElementTypeOid != 0 || (!network && type.CodecName != name) ||
                !(type.Kind == 'b' && type.BaseTypeOid == 0 ||
                  key.StartsWith("sys.", StringComparison.Ordinal) && type.Kind == 'd' && type.BaseTypeOid != 0))
                throw new NotSupportedException("The binary COPY base type is unavailable in the actual catalog.");
            layouts.GetFieldType(type.Oid);
            names[index] = name;
        }
        return names;
    }

    // The selector names the catalog identity; the layout is the field format the COPY stream carries, so the native
    // text types share the varlena layouts and the one-byte integers keep the signedness of their catalog codec.
    static (string Key, string Layout) Selector(KingbaseDbType type) => type switch
    {
        KingbaseDbType.Boolean => ("pg_catalog.bool", "bool"),
        KingbaseDbType.Smallint => ("pg_catalog.int2", "int2"),
        KingbaseDbType.Integer => ("pg_catalog.int4", "int4"),
        KingbaseDbType.Bigint => ("pg_catalog.int8", "int8"),
        KingbaseDbType.Oid => ("pg_catalog.oid", "oid"),
        KingbaseDbType.Real => ("pg_catalog.float4", "float4"),
        KingbaseDbType.Double => ("pg_catalog.float8", "float8"),
        KingbaseDbType.Text => ("pg_catalog.text", "text"),
        KingbaseDbType.Varchar => ("pg_catalog.varchar", "varchar"),
        KingbaseDbType.Char => ("pg_catalog.bpchar", "bpchar"),
        KingbaseDbType.Bytea => ("pg_catalog.bytea", "bytea"),
        KingbaseDbType.Uuid => ("pg_catalog.uuid", "uuid"),
        KingbaseDbType.Numeric => ("pg_catalog.numeric", "numeric"),
        KingbaseDbType.Date => ("pg_catalog.date", "date"),
        KingbaseDbType.Time => ("pg_catalog.time", "time"),
        KingbaseDbType.TimeTz => ("pg_catalog.timetz", "timetz"),
        KingbaseDbType.Timestamp => ("pg_catalog.timestamp", "timestamp"),
        KingbaseDbType.TimestampTz => ("pg_catalog.timestamptz", "timestamptz"),
        KingbaseDbType.Interval => ("pg_catalog.interval", "interval"),
        KingbaseDbType.Json => ("pg_catalog.json", "json"),
        KingbaseDbType.Jsonb => ("pg_catalog.jsonb", "jsonb"),
        KingbaseDbType.Bit => ("pg_catalog.bit", "bit"),
        KingbaseDbType.Varbit => ("pg_catalog.varbit", "varbit"),
        KingbaseDbType.Xml => ("pg_catalog.xml", "xml"),
        KingbaseDbType.Money => ("pg_catalog.money", "money"),
        KingbaseDbType.Binary => ("sys.binary", "binary"),
        KingbaseDbType.VarBinary => ("sys.varbinary", "varbinary"),
        KingbaseDbType.SqlServerMoney => ("sys.money", "sqlserver_money"),
        KingbaseDbType.SqlServerUniqueIdentifier => ("sys.uniqueidentifier", "uuid"),
        KingbaseDbType.SignedTinyint => ("sys.tinyint", "sbyte"),
        KingbaseDbType.UnsignedTinyint => ("sys.tinyint", "byte"),
        KingbaseDbType.UnsignedInteger => ("sys.uint4", "uint4"),
        KingbaseDbType.UnsignedBigint => ("sys.uint8", "uint8"),
        KingbaseDbType.VarcharByte => ("sys.varcharbyte", "varchar"),
        KingbaseDbType.CharByte => ("sys.bpcharbyte", "bpchar"),
        KingbaseDbType.NChar => ("sys.nchar", "bpchar"),
        KingbaseDbType.NVarchar => ("sys.nvarchar", "varchar"),
        KingbaseDbType.SqlServerBit => ("sys.bit", "sqlserver_bit"),
        KingbaseDbType.OracleDate => ("sys.date", "oracle_date"),
        KingbaseDbType.SqlServerDate => ("sys.date", "sqlserver_date"),
        KingbaseDbType.SqlServerDateTime => ("sys.datetime", "sqlserver_datetime"),
        KingbaseDbType.SqlServerDateTime2 => ("sys.datetime2", "sqlserver_datetime2"),
        KingbaseDbType.SqlServerSmallDateTime => ("sys.smalldatetime", "sqlserver_smalldatetime"),
        KingbaseDbType.SqlServerTime => ("sys.time", "sqlserver_time"),
        KingbaseDbType.MySqlDate => ("sys.date", "mysql_date"),
        KingbaseDbType.MySqlDateTime => ("sys.datetime", "mysql_datetime"),
        KingbaseDbType.MySqlTime => ("sys.time", "mysql_time"),
        KingbaseDbType.MySqlYear => ("sys.year", "mysql_year"),
        KingbaseDbType.Int128 => ("pg_catalog.int16", "int16"),
        KingbaseDbType.MySqlTimestamp => ("sys.timestamp", "mysql_timestamp"),
        KingbaseDbType.Inet => ("pg_catalog.inet", "inet"),
        KingbaseDbType.Cidr => ("pg_catalog.cidr", "cidr"),
        KingbaseDbType.MacAddr => ("pg_catalog.macaddr", "macaddr"),
        KingbaseDbType.MacAddr8 => ("pg_catalog.macaddr8", "macaddr8"),
        KingbaseDbType.OracleIntervalYm => ("sys.yminterval", "oracle_yminterval"),
        KingbaseDbType.OracleIntervalDs => ("sys.dsinterval", "oracle_dsinterval"),
        _ => throw new NotSupportedException("This type has no implemented binary COPY codec.")
    };

    internal static byte[]? Encode(string name, object? value, int budget)
    {
        if (value is null or DBNull) return null;
        if (name == "name")
        {
            if (value is not string nameText || nameText.IndexOf('\0') >= 0)
                throw new InvalidCastException("Binary COPY name input requires a NUL-free String.");
            var nameBytes = PgBinary.Utf8.GetBytes(nameText);
            if (nameBytes.Length > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
            return nameBytes;
        }
        if (name == "char")
        {
            if (value is not string charText || charText.Length != 1 || charText[0] > 127)
                throw new InvalidCastException("Binary COPY char input requires a one-character ASCII String.");
            if (budget < 1) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
            return [(byte)charText[0]];
        }
        if (name == "sqlserver_bit")
        {
            if (value is not bool flag) throw new InvalidCastException("Binary COPY sys.bit input requires a Boolean.");
            if (budget < 1) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
            return [flag ? (byte)1 : (byte)0];
        }
        if (name == "int16")
        {
            if (budget < 16) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
            var wide = value switch
            {
                BigInteger exact => exact,
                ulong unsigned => unsigned,
                _ => throw new InvalidCastException("Binary COPY int16 input requires the exact BigInteger or UInt64 value.")
            };
            var limit = BigInteger.One << 127;
            if (wide < -limit || wide >= limit) throw new ArgumentOutOfRangeException(nameof(value), "Binary COPY int16 value is outside the 128-bit range.");
            var payload = new byte[16];
            var magnitude = wide.Sign < 0 ? wide + (limit << 1) : wide;
            for (var index = 15; index >= 0; index--) { payload[index] = (byte)(magnitude & 0xFF); magnitude >>= 8; }
            return payload;
        }
        if (name is "money" or "sqlserver_money")
        {
            var money = name == "money";
            // The negative bound is one minor unit below -max, so it maps exactly onto long.MinValue.
            var high = money ? 92233720368547758.07m : 922337203685477.5807m;
            var low = money ? -92233720368547758.08m : -922337203685477.5808m;
            if (value is not decimal amount) throw new InvalidCastException("Binary COPY money input requires a decimal.");
            if (amount < low || amount > high) throw new ArgumentException("Binary COPY money value is outside the 64-bit range.");
            var scaled = decimal.Round(amount * (money ? 100m : 10000m), 0, MidpointRounding.AwayFromZero);
            if (scaled is < long.MinValue or > long.MaxValue) throw new ArgumentException("Binary COPY money value is outside the 64-bit range.");
            name = "int8"; value = (long)scaled;
        }
        if (PgBinaryCopyNetwork.Supports(name)) return PgBinaryCopyNetwork.Encode(name, value, budget);
        if (name == "xml") return PgBinaryCopyXml.Encode(value, budget);
        if (name is "point" or "line" or "lseg" or "box" or "circle" or "path" or "polygon")
            return EncodeGeometry(name, value);
        if (name == "tsvector") return EncodeTsVector(value);
        if (name == "tsquery") return EncodeTsQuery(value);
        if (name == "pg_lsn")
        {
            if (value is not string lsn) throw new InvalidCastException("Binary COPY input requires a pg_lsn string.");
            var parts = lsn.Split('/');
            if (parts.Length != 2 || !uint.TryParse(parts[0], System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var high) ||
                !uint.TryParse(parts[1], System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var low))
                throw new InvalidCastException("Binary COPY input requires a pg_lsn value in X/Y hexadecimal form.");
            var lsnBytes = new byte[8]; PgBinary.WriteInt32(lsnBytes, 0, unchecked((int)high)); PgBinary.WriteInt32(lsnBytes, 4, unchecked((int)low));
            return lsnBytes;
        }
        if (name == "numeric") return PgBinaryCopyNumeric.Encode(value, budget);
        if (name is "oracle_yminterval" or "oracle_dsinterval")
        {
            if (budget < 16) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
            var interval = new byte[16];
            if (name == "oracle_yminterval")
            {
                if (value is not KingbaseIntervalYm ym) throw new InvalidCastException("Binary COPY yminterval input requires KingbaseIntervalYm.");
                PgBinary.WriteInt32(interval, 12, checked((int)ym.Months));
            }
            else
            {
                if (value is not KingbaseIntervalDs ds) throw new InvalidCastException("Binary COPY dsinterval input requires KingbaseIntervalDs.");
                WriteInt64(interval, 0, ds.Nanoseconds);
                PgBinary.WriteInt32(interval, 8, ds.Days);
            }
            return interval;
        }
        if (PgBinaryCopyTemporal.Supports(name)) return PgBinaryCopyTemporal.Encode(name, value, budget);
        if (name is "bit" or "varbit") return PgBinaryCopyBits.Encode(value, budget);
        if (name == "mysql_bit")
        {
            if (value is not BitArray mysqlBits) throw new InvalidCastException("Binary COPY sys.bit input requires a BitArray.");
            return PgMySqlBit.Encode(mysqlBits, budget);
        }
        var length = name switch {
            "bool" when value is bool => 1, "int2" when value is short => 2,
            "int4" when value is int => 4, "int8" when value is long => 8, "oid" or "xid" or "cid" when value is uint => 4,
            "sbyte" when value is sbyte => 1, "byte" when value is byte => 1,
            "uint4" when value is uint => 4, "uint8" or "xid8" when value is ulong => 8,
            "float4" when value is float => 4, "float8" when value is double => 8, "uuid" when value is Guid => 16,
            "bytea" or "binary" or "varbinary" when value is byte[] bytes => bytes.Length,
            "text" or "varchar" or "bpchar" or "json" or "jsonb" or "jsonpath" when value is string text && text.IndexOf('\0') < 0 => checked(PgBinary.Utf8.GetByteCount(text) + (name is "jsonb" or "jsonpath" ? 1 : 0)),
            _ => throw new InvalidCastException("Binary COPY input requires the exact supported CLR type and valid text.") };
        if (length > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        if (value is string s)
        {
            var bytes = new byte[length]; var offset = name is "jsonb" or "jsonpath" ? 1 : 0;
            if (offset != 0) bytes[0] = 1;
            PgBinary.Utf8.GetBytes(s, 0, s.Length, bytes, offset); return bytes;
        }
        if (value is byte[] b) return (byte[])b.Clone();
        if (value is Guid guid) { var bytes = guid.ToByteArray(); GuidOrder(bytes); return bytes; }
        if (value is bool boolean) return new byte[] { boolean ? (byte)1 : (byte)0 };
        if (value is float single) return Network(BitConverter.GetBytes(single));
        if (value is double number) return Network(BitConverter.GetBytes(number));
        var result = new byte[length];
        var integer = value switch
        {
            sbyte tiny => (ulong)(long)tiny, byte octet => octet, short small => (ulong)(long)small,
            int i => (ulong)(long)i, long big => (ulong)big, uint oid => oid, ulong wide => wide, _ => 0UL
        };
        for (var i = length - 1; i >= 0; i--) { result[i] = (byte)integer; integer >>= 8; }
        return result;
    }

    internal static object Decode(string name, byte[] bytes)
    {
        if (name == "name")
        {
            string nameText;
            try { nameText = PgBinary.Utf8.GetString(bytes); }
            catch (System.Text.DecoderFallbackException) { throw Invalid(); }
            return nameText.IndexOf('\0') < 0 ? nameText : throw Invalid();
        }
        if (name == "char")
        {
            if (bytes.Length != 1 || bytes[0] > 127) throw Invalid();
            return ((char)bytes[0]).ToString();
        }
        if (name == "sqlserver_bit")
        {
            if (bytes.Length != 1 || bytes[0] > 1) throw Invalid();
            return bytes[0] == 1;
        }
        if (name == "pg_lsn")
        {
            if (bytes.Length != 8) throw Invalid();
            return $"{unchecked((uint)PgBinary.ReadInt32(bytes, 0)):X}/{unchecked((uint)PgBinary.ReadInt32(bytes, 4)):X}";
        }
        if (name is "point" or "line" or "lseg" or "box" or "circle" or "path" or "polygon")
            return DecodeGeometry(name, bytes);
        if (name == "tsvector") return DecodeTsVector(bytes);
        if (name == "tsquery") return DecodeTsQuery(bytes);
        if (name == "int16")
        {
            if (bytes.Length != 16) throw Invalid();
            var little = (byte[])bytes.Clone(); Array.Reverse(little);
            return new BigInteger(little);
        }
        if (name is "money" or "sqlserver_money")
        {
            if (bytes.Length != 8) throw Invalid();
            return BitConverter.ToInt64(Network((byte[])bytes.Clone()), 0) / (name == "money" ? 100m : 10000m);
        }
        if (PgBinaryCopyNetwork.Supports(name)) return PgBinaryCopyNetwork.Decode(name, bytes);
        if (name == "numeric") return PgBinaryCopyNumeric.Decode(bytes);
        if (name is "oracle_yminterval" or "oracle_dsinterval")
        {
            if (bytes.Length != 16) throw Invalid();
            if (name == "oracle_yminterval")
            {
                if (bytes[0] != 0 || bytes[1] != 0 || bytes[2] != 0 || bytes[3] != 0 ||
                    bytes[4] != 0 || bytes[5] != 0 || bytes[6] != 0 || bytes[7] != 0 ||
                    bytes[8] != 0 || bytes[9] != 0 || bytes[10] != 0 || bytes[11] != 0) throw Invalid();
                return new KingbaseIntervalYm(PgBinary.ReadInt32(bytes, 12));
            }
            if (bytes[12] != 0 || bytes[13] != 0 || bytes[14] != 0 || bytes[15] != 0) throw Invalid();
            return new KingbaseIntervalDs(PgBinary.ReadInt32(bytes, 8), ReadInt64(bytes, 0));
        }
        if (PgBinaryCopyTemporal.Supports(name)) return PgBinaryCopyTemporal.Decode(name, bytes);
        if (name is "bit" or "varbit") return PgBinaryCopyBits.Decode(bytes);
        if (name == "mysql_bit") return PgMySqlBit.Decode(bytes);
        var size = name switch
        {
            "bool" or "sbyte" or "byte" => 1, "int2" => 2, "int4" or "oid" or "xid" or "cid" or "float4" or "uint4" => 4,
            "int8" or "float8" or "uint8" or "xid8" => 8, "uuid" => 16, _ => -1
        };
        if (size != -1 && bytes.Length != size) throw Invalid();
        switch (name)
        {
            case "bool": return bytes[0] switch { 0 => false, 1 => true, _ => throw Invalid() };
            case "sbyte": return (sbyte)bytes[0];
            case "byte": return bytes[0];
            case "int2": return (short)((bytes[0] << 8) | bytes[1]);
            case "int4": return PgBinary.ReadInt32(bytes, 0);
            case "oid": return (uint)PgBinary.ReadInt32(bytes, 0);
            case "xid": case "cid": return (uint)PgBinary.ReadInt32(bytes, 0);
            case "int8": ulong number = 0; foreach (var b in bytes) number = (number << 8) | b; return (long)number;
            case "uint4": return (uint)PgBinary.ReadInt32(bytes, 0);
            case "uint8": case "xid8": ulong wide = 0; foreach (var b in bytes) wide = (wide << 8) | b; return wide;
            case "float4": return BitConverter.ToSingle(Network((byte[])bytes.Clone()), 0);
            case "float8": return BitConverter.ToDouble(Network((byte[])bytes.Clone()), 0);
            case "uuid": var uuid = (byte[])bytes.Clone(); GuidOrder(uuid); return new Guid(uuid);
            case "bytea": return (byte[])bytes.Clone();
            case "binary": case "varbinary": return (byte[])bytes.Clone();
            case "text": case "varchar": case "bpchar": case "json": case "jsonb": case "jsonpath": case "xml":
                string text;
                var offset = name is "jsonb" or "jsonpath" ? 1 : 0;
                if (offset != 0 && (bytes.Length == 0 || bytes[0] != 1)) throw Invalid();
                try { text = PgBinary.Utf8.GetString(bytes, offset, bytes.Length - offset); } catch (System.Text.DecoderFallbackException) { throw Invalid(); }
                return text.IndexOf('\0') < 0 ? text : throw Invalid();
            default: throw new NotSupportedException("This type has no implemented binary COPY codec.");
        }
    }
    static byte[] Network(byte[] bytes) { if (BitConverter.IsLittleEndian) Array.Reverse(bytes); return bytes; }
    static void GuidOrder(byte[] bytes) { Array.Reverse(bytes, 0, 4); Array.Reverse(bytes, 4, 2); Array.Reverse(bytes, 6, 2); }
    static byte[] EncodeGeometry(string name, object value)
    {
        if (value is not string text) throw new InvalidCastException("Binary COPY geometry input requires its server text form.");
        var numbers = GeometryNumbers(text);
        if (name == "path")
        {
            if (numbers.Length % 2 != 0) throw new InvalidCastException("Invalid geometry path.");
            var closed = text.TrimStart().StartsWith("(", StringComparison.Ordinal);
            var bytes = new byte[5 + 8 * numbers.Length]; bytes[0] = closed ? (byte)1 : (byte)0;
            PgBinary.WriteInt32(bytes, 1, numbers.Length / 2);
            for (var i = 0; i < numbers.Length; i++) WriteGeometryDouble(bytes, 5 + 8 * i, numbers[i]);
            return bytes;
        }
        if (name == "polygon")
        {
            if (numbers.Length % 2 != 0) throw new InvalidCastException("Invalid geometry polygon.");
            var bytes = new byte[4 + 8 * numbers.Length]; PgBinary.WriteInt32(bytes, 0, numbers.Length / 2);
            for (var i = 0; i < numbers.Length; i++) WriteGeometryDouble(bytes, 4 + 8 * i, numbers[i]);
            return bytes;
        }
        var expected = name == "point" ? 2 : name is "line" or "circle" ? 3 : 4;
        if (numbers.Length != expected) throw new InvalidCastException("Invalid geometry value.");
        var fixedBytes = new byte[8 * expected];
        for (var i = 0; i < numbers.Length; i++) WriteGeometryDouble(fixedBytes, 8 * i, numbers[i]);
        return fixedBytes;
    }
    static string DecodeGeometry(string name, byte[] bytes)
    {
        static string Point(byte[] data, int offset) => "(" + GeometryDouble(data, offset).ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "," +
            GeometryDouble(data, offset + 8).ToString("R", System.Globalization.CultureInfo.InvariantCulture) + ")";
        static void Length(byte[] data, int expected) { if (data.Length != expected) throw Invalid(); }
        if (name == "point") { Length(bytes, 16); return Point(bytes, 0); }
        if (name == "line")
        {
            Length(bytes, 24);
            return "{" + string.Join(",", Enumerable.Range(0, 3).Select(i => GeometryDouble(bytes, 8 * i).ToString("R", System.Globalization.CultureInfo.InvariantCulture))) + "}";
        }
        if (name == "lseg") { Length(bytes, 32); return "[" + Point(bytes, 0) + "," + Point(bytes, 16) + "]"; }
        if (name == "box") { Length(bytes, 32); return Point(bytes, 0) + "," + Point(bytes, 16); }
        if (name == "circle") { Length(bytes, 24); return "<" + Point(bytes, 0) + "," + GeometryDouble(bytes, 16).ToString("R", System.Globalization.CultureInfo.InvariantCulture) + ">"; }
        if (name == "path")
        {
            if (bytes.Length < 5) throw Invalid();
            var count = PgBinary.ReadInt32(bytes, 1); if (count < 0 || bytes.Length != 5 + 16 * count) throw Invalid();
            var points = string.Join(",", Enumerable.Range(0, count).Select(i => Point(bytes, 5 + 16 * i)));
            return bytes[0] == 0 ? "[" + points + "]" : "(" + points + ")";
        }
        if (name == "polygon")
        {
            if (bytes.Length < 4) throw Invalid();
            var count = PgBinary.ReadInt32(bytes, 0); if (count < 0 || bytes.Length != 4 + 16 * count) throw Invalid();
            return "(" + string.Join(",", Enumerable.Range(0, count).Select(i => Point(bytes, 4 + 16 * i))) + ")";
        }
        throw Invalid();
    }
    static double[] GeometryNumbers(string text) => text.Split([',', '(', ')', '[', ']', '{', '}', '<', '>', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(part => double.Parse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
    static void WriteGeometryDouble(byte[] bytes, int offset, double value)
    {
        var little = BitConverter.GetBytes(value); if (BitConverter.IsLittleEndian) Array.Reverse(little);
        Buffer.BlockCopy(little, 0, bytes, offset, 8);
    }
    static double GeometryDouble(byte[] bytes, int offset)
    {
        var little = new byte[8]; Buffer.BlockCopy(bytes, offset, little, 0, 8);
        if (BitConverter.IsLittleEndian) Array.Reverse(little); return BitConverter.ToDouble(little, 0);
    }
    static byte[] EncodeTsVector(object value)
    {
        if (value is not string text) throw new InvalidCastException("Binary COPY tsvector input requires its server text form.");
        var entries = new List<(string Lexeme, ushort[] Positions)>();
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) break;
            string lexeme;
            if (text[i] == '\'')
            {
                i++; var builder = new StringBuilder();
                while (i < text.Length)
                {
                    if (text[i] == '\'' && i + 1 < text.Length && text[i + 1] == '\'') { builder.Append('\''); i += 2; }
                    else if (text[i] == '\'') { i++; break; }
                    else builder.Append(text[i++]);
                }
                lexeme = builder.ToString();
            }
            else
            {
                var start = i; while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != ':') i++;
                lexeme = text.Substring(start, i - start);
            }
            var positions = new List<ushort>();
            if (i < text.Length && text[i] == ':')
            {
                i++;
                while (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    var start = i; while (i < text.Length && char.IsDigit(text[i])) i++;
                    if (start == i || !int.TryParse(text.Substring(start, i - start), out var position) || position is < 0 or > 0x3FFF)
                        throw new InvalidCastException("Invalid tsvector position.");
                    var weight = 0;
                    if (i < text.Length && text[i] is 'A' or 'B' or 'C' or 'D')
                    { weight = text[i] switch { 'A' => 3, 'B' => 2, 'C' => 1, _ => 0 }; i++; }
                    positions.Add((ushort)((weight << 14) | position));
                    if (i < text.Length && text[i] == ',') i++; else break;
                }
            }
            entries.Add((lexeme, positions.ToArray()));
        }
        entries.Sort((left, right) => string.CompareOrdinal(left.Lexeme, right.Lexeme));
        using var stream = new MemoryStream();
        WriteBigEndian(stream, entries.Count);
        foreach (var entry in entries)
        {
            var bytes = Encoding.UTF8.GetBytes(entry.Lexeme); stream.Write(bytes, 0, bytes.Length); stream.WriteByte(0);
            stream.WriteByte((byte)(entry.Positions.Length >> 8)); stream.WriteByte((byte)entry.Positions.Length);
            foreach (var position in entry.Positions) { stream.WriteByte((byte)(position >> 8)); stream.WriteByte((byte)position); }
        }
        return stream.ToArray();
    }
    static string DecodeTsVector(byte[] bytes)
    {
        if (bytes.Length < 4) throw Invalid();
        var count = PgBinary.ReadInt32(bytes, 0); if (count < 0 || count > 1_000_000) throw Invalid();
        var offset = 4; var builder = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            var end = Array.IndexOf(bytes, (byte)0, offset); if (end < 0) throw Invalid();
            string lexeme;
            try { lexeme = Encoding.UTF8.GetString(bytes, offset, end - offset); } catch (DecoderFallbackException) { throw Invalid(); }
            offset = end + 1; if (offset + 2 > bytes.Length) throw Invalid();
            var positionCount = (bytes[offset] << 8) | bytes[offset + 1]; offset += 2;
            if (offset + 2 * positionCount > bytes.Length) throw Invalid();
            if (i != 0) builder.Append(' ');
            builder.Append('\'').Append(lexeme.Replace("'", "''")).Append('\'');
            if (positionCount != 0)
            {
                builder.Append(':');
                for (var j = 0; j < positionCount; j++)
                {
                    if (j != 0) builder.Append(',');
                    var position = (bytes[offset] << 8) | bytes[offset + 1]; offset += 2;
                    builder.Append(position & 0x3FFF);
                    var weight = position >> 14;
                    if (weight != 0) builder.Append(weight switch { 3 => 'A', 2 => 'B', 1 => 'C', _ => 'D' });
                }
            }
        }
        if (offset != bytes.Length) throw Invalid();
        return builder.ToString();
    }
    sealed class TsQueryItem
    {
        internal bool Operator;
        internal string Lexeme = "";
        internal int Weight, Oper, Distance, Precedence;
        internal bool Prefix, RightAssoc;
    }
    static byte[] EncodeTsQuery(object value)
    {
        if (value is not string text) throw new InvalidCastException("Binary COPY tsquery input requires its server text form.");
        var output = new List<TsQueryItem>(); var pending = new Stack<TsQueryItem>(); var i = 0;
        void Pop() { output.Add(pending.Pop()); }
        void Push(TsQueryItem item)
        {
            while (pending.Count != 0 && pending.Peek().Oper != 0 &&
                (pending.Peek().Precedence > item.Precedence ||
                 pending.Peek().Precedence == item.Precedence && !item.RightAssoc)) Pop();
            pending.Push(item);
        }
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) break;
            var c = text[i];
            if (c == '(') { pending.Push(new TsQueryItem { Precedence = -1 }); i++; continue; }
            if (c == ')')
            {
                while (pending.Count != 0 && pending.Peek().Precedence != -1) Pop();
                if (pending.Count == 0) throw new InvalidCastException("Unbalanced tsquery parentheses.");
                pending.Pop(); i++; continue;
            }
            if (c == '!')
            {
                Push(new TsQueryItem { Operator = true, Oper = 1, Precedence = 4, RightAssoc = true }); i++; continue;
            }
            if (c is '&' or '|')
            {
                Push(new TsQueryItem { Operator = true, Oper = c == '&' ? 2 : 3, Precedence = c == '&' ? 2 : 1 }); i++; continue;
            }
            if (c == '<')
            {
                var end = text.IndexOf('>', i + 1); if (end < 0) throw new InvalidCastException("Invalid tsquery phrase operator.");
                var inner = text.Substring(i + 1, end - i - 1);
                var distance = inner == "-" ? 1 : int.Parse(inner, System.Globalization.CultureInfo.InvariantCulture);
                if (distance < 1 || distance > 0xFFFF) throw new InvalidCastException("Invalid tsquery phrase distance.");
                Push(new TsQueryItem { Operator = true, Oper = 4, Distance = distance, Precedence = 3 }); i = end + 1; continue;
            }
            string lexeme;
            if (c == '\'')
            {
                i++; var builder = new StringBuilder();
                while (i < text.Length)
                {
                    if (text[i] == '\'' && i + 1 < text.Length && text[i + 1] == '\'') { builder.Append('\''); i += 2; }
                    else if (text[i] == '\'') { i++; break; }
                    else builder.Append(text[i++]);
                }
                lexeme = builder.ToString();
            }
            else
            {
                var start = i; while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('(' or ')' or '!' or '&' or '|' or '<')) i++;
                lexeme = text.Substring(start, i - start);
            }
            if (lexeme.Length == 0) throw new InvalidCastException("Invalid tsquery operand.");
            var weight = 0; var prefix = false;
            if (i < text.Length && text[i] == ':')
            {
                i++;
                while (i < text.Length)
                {
                    var ch = text[i];
                    if (ch is >= 'A' and <= 'D') { weight |= 1 << ('D' - ch); i++; }
                    else if (ch == '*') { prefix = true; i++; }
                    else break;
                }
            }
            output.Add(new TsQueryItem { Lexeme = lexeme, Weight = weight, Prefix = prefix });
        }
        while (pending.Count != 0)
        {
            if (pending.Peek().Precedence == -1) throw new InvalidCastException("Unbalanced tsquery parentheses.");
            Pop();
        }
        using var stream = new MemoryStream(); WriteBigEndian(stream, output.Count);
        for (var k = output.Count - 1; k >= 0; k--)
        {
            var item = output[k];
            if (item.Operator)
            {
                stream.WriteByte(2); stream.WriteByte((byte)item.Oper);
                if (item.Oper == 4) { stream.WriteByte((byte)(item.Distance >> 8)); stream.WriteByte((byte)item.Distance); }
            }
            else
            {
                stream.WriteByte(1); stream.WriteByte((byte)item.Weight); stream.WriteByte((byte)(item.Prefix ? 1 : 0));
                var bytes = Encoding.UTF8.GetBytes(item.Lexeme); stream.Write(bytes, 0, bytes.Length); stream.WriteByte(0);
            }
        }
        return stream.ToArray();
    }
    sealed class TsQueryNode
    {
        internal bool Operator;
        internal string Lexeme = "";
        internal int Weight, Oper, Distance;
        internal bool Prefix;
        internal TsQueryNode? Left, Right;
    }
    static string DecodeTsQuery(byte[] bytes)
    {
        if (bytes.Length < 4) throw Invalid();
        var count = PgBinary.ReadInt32(bytes, 0); if (count < 0 || count > 1_000_000) throw Invalid();
        var offset = 4; var items = new List<TsQueryNode>();
        for (var i = 0; i < count; i++)
        {
            if (offset >= bytes.Length) throw Invalid();
            var type = bytes[offset++];
            if (type == 2)
            {
                if (offset >= bytes.Length) throw Invalid();
                var oper = bytes[offset++];
                if (oper is < 1 or > 4) throw Invalid();
                var distance = 1;
                if (oper == 4) { if (offset + 2 > bytes.Length) throw Invalid(); distance = (bytes[offset] << 8) | bytes[offset + 1]; offset += 2; }
                items.Add(new TsQueryNode { Operator = true, Oper = oper, Distance = distance });
            }
            else if (type == 1)
            {
                if (offset + 2 > bytes.Length) throw Invalid();
                var weight = bytes[offset++]; var prefix = bytes[offset++] != 0;
                var end = Array.IndexOf(bytes, (byte)0, offset); if (end < 0) throw Invalid();
                string lexeme;
                try { lexeme = Encoding.UTF8.GetString(bytes, offset, end - offset); } catch (DecoderFallbackException) { throw Invalid(); }
                offset = end + 1;
                items.Add(new TsQueryNode { Lexeme = lexeme, Weight = weight, Prefix = prefix });
            }
            else throw Invalid();
        }
        if (offset != bytes.Length || items.Count == 0) throw Invalid();
        items.Reverse();
        var stack = new Stack<TsQueryNode>();
        foreach (var item in items)
        {
            if (!item.Operator) { stack.Push(item); continue; }
            if (item.Oper == 1)
            {
                if (stack.Count == 0) throw Invalid();
                item.Left = stack.Pop();
            }
            else
            {
                if (stack.Count < 2) throw Invalid();
                item.Right = stack.Pop(); item.Left = stack.Pop();
            }
            stack.Push(item);
        }
        if (stack.Count != 1) throw Invalid();
        return FormatTsQuery(stack.Pop());
    }
    static string FormatTsQuery(TsQueryNode node)
    {
        if (!node.Operator)
        {
            var text = "'" + node.Lexeme.Replace("'", "''") + "'";
            if (node.Weight != 0 || node.Prefix)
            {
                text += ":";
                for (var i = 0; i < 4; i++) if ((node.Weight & (8 >> i)) != 0) text += (char)('A' + i);
                if (node.Prefix) text += "*";
            }
            return text;
        }
        if (node.Oper == 1)
        {
            var child = node.Left!;
            return "!" + (child.Operator && child.Oper != 1 ? "( " + FormatTsQuery(child) + " )" : FormatTsQuery(child));
        }
        var precedence = node.Oper == 2 ? 2 : node.Oper == 3 ? 1 : 3;
        var left = node.Left!; var right = node.Right!;
        var leftText = left.Operator && Precedence(left) < precedence ? "( " + FormatTsQuery(left) + " )" : FormatTsQuery(left);
        var rightText = right.Operator && Precedence(right) <= precedence ? "( " + FormatTsQuery(right) + " )" : FormatTsQuery(right);
        var op = node.Oper == 2 ? "&" : node.Oper == 3 ? "|" : node.Distance == 1 ? "<->" : "<" + node.Distance + ">";
        return leftText + " " + op + " " + rightText;
    }
    static int Precedence(TsQueryNode node) => node.Oper == 2 ? 2 : node.Oper == 3 ? 1 : node.Oper == 4 ? 3 : 4;
    static void WriteBigEndian(Stream stream, int value)
    {
        var bytes = new byte[4]; PgBinary.WriteInt32(bytes, 0, value); stream.Write(bytes, 0, 4);
    }
    static long ReadInt64(byte[] bytes, int offset)
    {
        long value = 0;
        for (var i = 0; i < 8; i++) value = (value << 8) | bytes[offset + i];
        return value;
    }
    static void WriteInt64(byte[] bytes, int offset, long value)
    {
        var unsigned = unchecked((ulong)value);
        for (var i = 7; i >= 0; i--) { bytes[offset + i] = (byte)unsigned; unsigned >>= 8; }
    }
    static IOException Invalid() => new("Invalid binary COPY value.");
}
