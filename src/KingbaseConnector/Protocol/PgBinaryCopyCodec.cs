using System.Numerics;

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
        if (name == "numeric") return PgBinaryCopyNumeric.Encode(value, budget);
        if (PgBinaryCopyTemporal.Supports(name)) return PgBinaryCopyTemporal.Encode(name, value, budget);
        if (name is "bit" or "varbit") return PgBinaryCopyBits.Encode(value, budget);
        var length = name switch {
            "bool" when value is bool => 1, "int2" when value is short => 2,
            "int4" when value is int => 4, "int8" when value is long => 8, "oid" or "xid" or "cid" when value is uint => 4,
            "sbyte" when value is sbyte => 1, "byte" when value is byte => 1,
            "uint4" when value is uint => 4, "uint8" when value is ulong => 8,
            "float4" when value is float => 4, "float8" when value is double => 8, "uuid" when value is Guid => 16,
            "bytea" or "binary" or "varbinary" when value is byte[] bytes => bytes.Length,
            "text" or "varchar" or "bpchar" or "json" or "jsonb" when value is string text && text.IndexOf('\0') < 0 => checked(PgBinary.Utf8.GetByteCount(text) + (name == "jsonb" ? 1 : 0)),
            _ => throw new InvalidCastException("Binary COPY input requires the exact supported CLR type and valid text.") };
        if (length > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        if (value is string s)
        {
            var bytes = new byte[length]; var offset = name == "jsonb" ? 1 : 0;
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
        if (PgBinaryCopyTemporal.Supports(name)) return PgBinaryCopyTemporal.Decode(name, bytes);
        if (name is "bit" or "varbit") return PgBinaryCopyBits.Decode(bytes);
        var size = name switch
        {
            "bool" or "sbyte" or "byte" => 1, "int2" => 2, "int4" or "oid" or "xid" or "cid" or "float4" or "uint4" => 4,
            "int8" or "float8" or "uint8" => 8, "uuid" => 16, _ => -1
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
            case "uint8": ulong wide = 0; foreach (var b in bytes) wide = (wide << 8) | b; return wide;
            case "float4": return BitConverter.ToSingle(Network((byte[])bytes.Clone()), 0);
            case "float8": return BitConverter.ToDouble(Network((byte[])bytes.Clone()), 0);
            case "uuid": var uuid = (byte[])bytes.Clone(); GuidOrder(uuid); return new Guid(uuid);
            case "bytea": return (byte[])bytes.Clone();
            case "binary": case "varbinary": return (byte[])bytes.Clone();
            case "text": case "varchar": case "bpchar": case "json": case "jsonb": case "xml":
                string text;
                var offset = name == "jsonb" ? 1 : 0;
                if (offset != 0 && (bytes.Length == 0 || bytes[0] != 1)) throw Invalid();
                try { text = PgBinary.Utf8.GetString(bytes, offset, bytes.Length - offset); } catch (System.Text.DecoderFallbackException) { throw Invalid(); }
                return text.IndexOf('\0') < 0 ? text : throw Invalid();
            default: throw new NotSupportedException("This type has no implemented binary COPY codec.");
        }
    }
    static byte[] Network(byte[] bytes) { if (BitConverter.IsLittleEndian) Array.Reverse(bytes); return bytes; }
    static void GuidOrder(byte[] bytes) { Array.Reverse(bytes, 0, 4); Array.Reverse(bytes, 4, 2); Array.Reverse(bytes, 6, 2); }
    static IOException Invalid() => new("Invalid binary COPY value.");
}
