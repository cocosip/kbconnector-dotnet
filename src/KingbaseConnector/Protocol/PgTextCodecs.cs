using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace KingbaseConnector.Protocol;

internal sealed class PgTextCodecs
{
    /// <summary>The PostgreSQL catalog OID of the void pseudo-type.</summary>
    internal const uint VoidOid = 2278;
    internal const uint RecordOid = 2249;
    const int MaxTextBytes = 1024 * 1024;
    readonly PgTypeCatalog _catalog;

    internal PgTextCodecs(PgTypeCatalog catalog) => _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    internal Type GetFieldType(uint oid) => Resolve(oid).ClrType;
    internal string ResolveName(uint oid) => Resolve(oid).Name;
    // sys.binary/sys.varbinary text is 0x-prefixed hex, which the bytea field decoder cannot stream.
    internal bool IsPrefixedHexBinary(uint oid) =>
        _catalog.ByOid.TryGetValue(oid, out var type) && EffectiveCodec(type) is "binary" or "varbinary";
    // The placeholder marks a catalogued row whose scalar meaning the driver has not proven.
    internal const string PlaceholderText = "string";
    // Only a non-native domain borrows its base codec; a native alias keeps text until its spec proves a codec.
    // Follow nested domains with the same bounded chain used by label/network resolution so a domain of a domain
    // exposes the ultimate base codec instead of stopping at the intermediate placeholder.
    internal string EffectiveCodec(PgTypeDescription type) => EffectiveCodec(type, 0);

    string EffectiveCodec(PgTypeDescription type, int depth) =>
        type.CodecName == PlaceholderText && type.Kind == 'd' && type.Namespace != "sys" &&
        !(type.Namespace == "pg_catalog" && type.Name is "blob" or "clob" or "nclob") &&
        depth < 32 && _catalog.ByOid.TryGetValue(type.BaseTypeOid, out var baseType)
            ? EffectiveCodec(baseType, depth + 1) : type.CodecName;
    internal object DecodeStreaming(uint oid, string? text, string? dateStyle, string? intervalStyle, bool provider, int typeModifier = -1)
    {
        if (text is null) return DBNull.Value;
        var (name, type) = Resolve(oid);
        if (provider && NetworkFamily(oid) != 0)
            return DecodeProviderSpecific(oid, text, dateStyle, intervalStyle);
        if (type == typeof(string) || name == "bytea")
        {
            if (text.IndexOf('\0') >= 0) throw InvalidText();
            try { _ = PgBinary.Utf8.GetByteCount(text); } catch (EncoderFallbackException) { throw InvalidText(); }
            if (name == "char") ValidateInternalChar(text);
            ValidateDeclaredLabels(oid, text);
            return name == "bytea" ? DecodeBytes(text) : text;
        }
        var decoded = provider ? DecodeProviderSpecific(oid, text, dateStyle, intervalStyle) : Decode(oid, text, dateStyle, intervalStyle);
        if (decoded is BitArray bits && name == "mysql_bit")
        {
            // MySQL BIT(n) send trims leading zero bits; the column typmod restores the declared width.
            if (typeModifier > MaxTextBytes) throw TooLarge();
            if (typeModifier > bits.Length)
            {
                var padded = new BitArray(typeModifier);
                var offset = typeModifier - bits.Length;
                for (var i = 0; i < bits.Length; i++) padded[offset + i] = bits[i];
                return padded;
            }
        }
        return decoded;
    }
    internal Type GetProviderSpecificFieldType(uint oid)
    {
        if (_catalog.ByOid.TryGetValue(oid, out var declared) && declared.Kind == 'c' && declared.CompositeFields is not null)
            return typeof(KingbaseComposite);
        if (TryCompositeArray(oid, out _)) return typeof(KingbaseComposite[]);
        if (TryMoneyArray(oid, out _)) return typeof(decimal?[]);
        var arrayFamily = NetworkArrayFamily(oid);
        if (arrayFamily != 0)
            return (arrayFamily == 1 ? typeof(KingbaseInet?) : typeof(KingbaseMacAddress?)).MakeArrayType();
        return ScalarProviderType(oid);
    }
    Type ScalarProviderType(uint oid) => NetworkFamily(oid) switch
    {
        1 => typeof(KingbaseInet), 2 => typeof(KingbaseMacAddress),
        _ => Resolve(oid).Name switch
        {
            "numeric" => typeof(KingbaseNumeric), "date" => typeof(KingbaseDate), "timestamp" => typeof(KingbaseTimestamp),
            "timestamptz" => typeof(KingbaseTimestampTz), "oracle_date" => typeof(KingbaseTimestamp),
            "sqlserver_date" => typeof(KingbaseDate), "mysql_date" => typeof(KingbaseMySqlDate),
            "mysql_datetime" or "mysql_timestamp" => typeof(KingbaseMySqlDateTime), _ => GetFieldType(oid)
        }
    };
    internal object DecodeProviderSpecific(uint oid, string? text, string? dateStyle = null, string? intervalStyle = null, int typeModifier = -1)
    {
        var name = Resolve(oid).Name;
        if (_catalog.ByOid.TryGetValue(oid, out var compositeType) && compositeType.Kind == 'c' && compositeType.CompositeFields is { } compositeFields)
        {
            if (text is null) return DBNull.Value;
            ValidateText(text);
            var rawFields = SplitComposite(text);
            if (rawFields.Length != compositeFields.Length) throw InvalidText();
            var values = new KingbaseCompositeField[rawFields.Length];
            for (var index = 0; index < rawFields.Length; index++)
            {
                var field = compositeFields[index];
                if (!_catalog.ByOid.TryGetValue(field.TypeOid, out var fieldType)) throw Unsupported();
                var raw = rawFields[index];
                var value = raw is null ? null : DecodeProviderSpecific(field.TypeOid, raw, dateStyle, intervalStyle);
                var typeName = fieldType.Namespace == "pg_catalog" ? fieldType.Name : fieldType.Namespace + "." + fieldType.Name;
                values[index] = new KingbaseCompositeField(field.Name, typeName, raw, value, field.TypeOid);
            }
            return new KingbaseComposite(values);
        }
        if (TryCompositeArray(oid, out var compositeElement))
        {
            if (text is null) return DBNull.Value;
            ValidateText(text);
            var bounds = ParseArrayBounds(text, out var body);
            var position = 0;
            var values = ParseProviderArrayBody(body, ref position, typeof(KingbaseComposite),
                field => (KingbaseComposite)DecodeProviderSpecific(compositeElement, field, dateStyle, intervalStyle), 0);
            if (position != body.Length) throw InvalidText();
            ValidateArrayBounds(bounds, values);
            return values;
        }
        if (TryMoneyArray(oid, out var moneyElement))
        {
            if (text is null) return DBNull.Value;
            ValidateText(text);
            var bounds = ParseArrayBounds(text, out var body);
            var position = 0;
            var values = ParseProviderArrayBody(body, ref position, typeof(decimal?),
                field => (decimal)Decode(moneyElement, field, dateStyle, intervalStyle), 0);
            if (position != body.Length) throw InvalidText();
            ValidateArrayBounds(bounds, values);
            return values;
        }
        var family = NetworkFamily(oid);
        if (family != 0)
        {
            if (text is null) return DBNull.Value;
            ValidateText(text);
            return family == 1 ? new KingbaseInet(text) : new KingbaseMacAddress(text);
        }
        var arrayFamily = NetworkArrayFamily(oid);
        if (arrayFamily != 0)
        {
            if (text is null) return DBNull.Value;
            ValidateText(text);
            var type = _catalog.ByOid[oid];
            var elementType = arrayFamily == 1 ? typeof(KingbaseInet?) : typeof(KingbaseMacAddress?);
            var bounds = ParseArrayBounds(text, out var body);
            var position = 0;
            var values = ParseProviderArrayBody(body, ref position, elementType,
                field => DecodeProviderSpecific(type.ElementTypeOid, field, dateStyle, intervalStyle), 0);
            if (position != body.Length) throw InvalidText();
            ValidateArrayBounds(bounds, values);
            return values;
        }
        if (PgNativeTemporalText.Supports(name))
        { if (text is null) return DBNull.Value; ValidateText(text); return PgNativeTemporalText.Decode(name, text, dateStyle, provider: true); }
        if (name is not ("numeric" or "date" or "timestamp" or "timestamptz")) return Decode(oid, text, dateStyle, intervalStyle, typeModifier);
        if (text is null) return DBNull.Value;
        ValidateText(text);
        if (name == "date") { RequireIsoDateStyle(dateStyle); return KingbaseDate.Parse(text); }
        if (name == "timestamp") { RequireIsoDateStyle(dateStyle); return KingbaseTimestamp.Parse(text); }
        if (name == "timestamptz") { RequireIsoDateStyle(dateStyle); return KingbaseTimestampTz.Parse(text); }
        return KingbaseNumeric.Parse(text);
    }

    // Network types are dynamic text-coded catalog rows; their provider CLR value is selected by pg_catalog type name.
    int NetworkFamily(uint oid)
    {
        for (var depth = 0; depth < 32 && _catalog.ByOid.TryGetValue(oid, out var type); depth++)
        {
            if (type.Namespace == "pg_catalog" && type.Kind == 'b')
                return type.Name switch { "inet" or "cidr" => 1, "macaddr" or "macaddr8" => 2, _ => 0 };
            if (type.Kind != 'd' || type.BaseTypeOid == 0) return 0;
            oid = type.BaseTypeOid;
        }
        return 0;
    }

    int NetworkArrayFamily(uint oid)
    {
        if (!_catalog.ByOid.TryGetValue(oid, out var type) || type.Category != 'A' || type.ElementTypeOid == 0) return 0;
        return NetworkFamily(type.ElementTypeOid);
    }

    bool TryCompositeArray(uint oid, out uint elementOid)
    {
        elementOid = 0;
        if (!_catalog.ByOid.TryGetValue(oid, out var array) || array.Category != 'A' || array.ElementTypeOid == 0 ||
            !_catalog.ByOid.TryGetValue(array.ElementTypeOid, out var element) ||
            element.Kind != 'c' || element.CompositeFields is null) return false;
        elementOid = element.Oid;
        return true;
    }

    bool TryMoneyArray(uint oid, out uint elementOid)
    {
        elementOid = 0;
        if (!_catalog.ByOid.TryGetValue(oid, out var array) || array.Category != 'A' || array.ElementTypeOid == 0 ||
            !_catalog.ByOid.TryGetValue(array.ElementTypeOid, out var element)) return false;
        var (name, clrType) = Resolve(element.Oid);
        if (name is not ("money" or "sqlserver_money") || clrType != typeof(decimal)) return false;
        elementOid = element.Oid;
        return true;
    }

    internal object Decode(uint oid, string? text, string? dateStyle = null, string? intervalStyle = null, int typeModifier = -1)
    {
        var (name, _) = Resolve(oid);
        if (text is null) return DBNull.Value;
        ValidateText(text);
        ValidateDeclaredLabels(oid, text);
        if (PgNativeTemporalText.Supports(name)) return PgNativeTemporalText.Decode(name, text, dateStyle, provider: false);
        switch (name)
        {
            case "array": return DecodeArray(oid, text, dateStyle, intervalStyle);
            case "int2vector": return DecodeInt2Vector(text);
            case "oidvector": return DecodeOidVector(text);
            case "record": return SplitComposite(text);
            case "range": return DecodeRange(oid, text, dateStyle, intervalStyle);
            case "multirange": return KingbaseMultirange.Parse(text);
            case "bool": return text switch { "t" => true, "f" => false, _ => throw InvalidText() };
            case "sqlserver_bit": return text switch { "1" => true, "0" => false, _ => throw InvalidText() };
            case "bit":
            case "varbit":
                var bits = new BitArray(text.Length);
                for (var i = 0; i < text.Length; i++) bits[i] = text[i] switch { '0' => false, '1' => true, _ => throw InvalidText() };
                return bits;
            case "mysql_bit":
                return PadMySqlBit(PgMySqlBit.FromBigEndianBytes(DecodePrefixedBytes(text)), typeModifier);
            case "sbyte":
                ValidateNumber(text, integer: true);
                if (sbyte.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var signedByte)) return signedByte;
                throw OutOfRange();
            case "byte":
                ValidateNumber(text, integer: true);
                if (text[0] != '-' && byte.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var unsignedByte)) return unsignedByte;
                throw OutOfRange();
            case "int2":
                ValidateNumber(text, integer: true);
                if (short.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var int2)) return int2;
                throw OutOfRange();
            case "int4":
                ValidateNumber(text, integer: true);
                if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var int4)) return int4;
                throw OutOfRange();
            case "int8":
                ValidateNumber(text, integer: true);
                if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var int8)) return int8;
                throw OutOfRange();
            case "oid":
            case "uint4":
            case "xid":
            case "cid":
                ValidateNumber(text, integer: true);
                if (text[0] == '-') throw InvalidText();
                if (uint.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var oidValue)) return oidValue;
                throw OutOfRange();
            case "uint8":
            case "xid8":
                ValidateNumber(text, integer: true);
                if (text[0] != '-' && ulong.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var unsignedLong)) return unsignedLong;
                throw OutOfRange();
            case "int16":
                ValidateNumber(text, integer: true);
                if (text.Length > 40 || !BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var wide)) throw OutOfRange();
                ValidateWide(wide); return wide;
            case "float4": return DecodeFloating(text, single: true);
            case "float8": return DecodeFloating(text, single: false);
            case "numeric": return KingbaseNumeric.Parse(text).ToDecimal();
            case "money": return DecodeMoney(text);
            case "sqlserver_money": return DecodePlainMoney(text);
            case "date": RequireIsoDateStyle(dateStyle); return KingbaseDate.Parse(text).ToDateTime();
            case "time": return PgTimeText.Parse(text);
            case "timetz": return KingbaseTimeTz.Parse(text);
            case "timestamp": RequireIsoDateStyle(dateStyle); return KingbaseTimestamp.Parse(text).ToDateTime();
            case "timestamptz": RequireIsoDateStyle(dateStyle); return KingbaseTimestampTz.Parse(text).ToDateTime();
            case "interval": return PgIntervalText.Parse(text, intervalStyle);
            case "oracle_yminterval": return KingbaseIntervalYm.Parse(text);
            case "oracle_dsinterval": return KingbaseIntervalDs.Parse(text);
            case "uuid":
                if (text.Length == 36 && Guid.TryParseExact(text, "D", out var uuid)) return uuid;
                throw InvalidText();
            case "bytea": return DecodeBytes(text);
            case "binary":
            case "varbinary": return DecodePrefixedBytes(text);
            case "char": ValidateInternalChar(text); return text;
            default: return text;
        }
    }

    internal string? Encode(uint oid, object? value)
    {
        var (name, clrType) = Resolve(oid);
        if (value is null || value is DBNull) return null;
        if (value is string label) ValidateDeclaredLabels(oid, label);
        if (name == "array") return EncodeArray(oid, value);
        if (name == "record")
        {
            // A declared composite accepts the field texts its Reader exposes; an anonymous record has no input type.
            if (_catalog.ByOid[oid].Kind == 'c')
            {
                if (value is string[] fields) return EncodeComposite(fields);
                if (value is KingbaseComposite composite)
                    return EncodeComposite(composite.Fields.Select(field => field.Text).ToArray());
                throw new InvalidCastException("A declared composite input requires its field texts as a string array or KingbaseComposite.");
            }
            throw new NotSupportedException("An anonymous record value is read-only; bind a declared composite type instead.");
        }
        // A range is written as its boundary value or its raw text form; the server still owns range input rules.
        if (name == "range")
        {
            var rangeText = value switch
            {
                KingbaseRange range => range.ToString(),
                string raw => raw,
                _ => throw new InvalidCastException("PG RANGE input requires KingbaseRange or its text form.")
            };
            ValidateText(rangeText);
            return rangeText;
        }
        if (name == "multirange")
        {
            var multirangeText = value switch
            {
                KingbaseMultirange multirange => multirange.ToString(),
                string raw => raw,
                _ => throw new InvalidCastException("PG MULTIRANGE input requires KingbaseMultirange or its text form.")
            };
            ValidateText(multirangeText);
            _ = KingbaseMultirange.Parse(multirangeText);
            return multirangeText;
        }
        if (PgNativeTemporalText.Supports(name)) return PgNativeTemporalText.Encode(name, value);
        // The runtime treats equal-size signed/unsigned primitive arrays as isinst-compatible, so compare the exact type.
        if (name == "int2vector")
        {
            if (value.GetType() != clrType) throw new InvalidCastException("int2vector input requires Int16[].");
            return EncodeVector((short[])value);
        }
        if (name == "oidvector")
        {
            if (value.GetType() != clrType) throw new InvalidCastException("oidvector input requires UInt32[].");
            return EncodeVector((uint[])value);
        }
        if (name == "int16" && value is BigInteger wide) { ValidateWide(wide); return wide.ToString(CultureInfo.InvariantCulture); }
        if (name == "int16" && value is ulong unsignedWide) return ((BigInteger)unsignedWide).ToString(CultureInfo.InvariantCulture);
        if (name == "int8" && value is uint unsignedInteger) return ((long)unsignedInteger).ToString(CultureInfo.InvariantCulture);
        if (name == "int2" && value is byte or sbyte) return Convert.ToInt16(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        if (name == "uint4" && value is byte smallUnsigned) return ((uint)smallUnsigned).ToString(CultureInfo.InvariantCulture);
        if (name == "numeric" && value is KingbaseNumeric numeric) return numeric.ToString();
        if (name == "interval") return value switch
        {
            KingbaseInterval interval => interval.ToString(),
            TimeSpan interval => KingbaseInterval.FromTimeSpan(interval).ToString(),
            _ => throw new InvalidCastException("PG INTERVAL input requires KingbaseInterval or exact TimeSpan.")
        };
        if (name == "oracle_yminterval") return value switch
        {
            KingbaseIntervalYm interval => interval.ToString(),
            _ => throw new InvalidCastException("Oracle YEAR TO MONTH input requires KingbaseIntervalYm.")
        };
        if (name == "oracle_dsinterval") return value switch
        {
            KingbaseIntervalDs interval => interval.ToString(),
            _ => throw new InvalidCastException("Oracle DAY TO SECOND input requires KingbaseIntervalDs.")
        };
        if (name == "timestamp") return value switch
        {
            KingbaseTimestamp timestamp => timestamp.ToString(),
            DateTime timestamp => KingbaseTimestamp.FromDateTime(timestamp).ToString(),
            _ => throw new InvalidCastException("PG TIMESTAMP input requires a calendar timestamp or Unspecified DateTime.")
        };
        if (name == "timestamptz") return value switch
        {
            KingbaseTimestampTz timestamp => timestamp.ToString(),
            DateTime timestamp => KingbaseTimestampTz.FromDateTime(timestamp).ToString(),
            DateTimeOffset timestamp => KingbaseTimestampTz.FromDateTimeOffset(timestamp).ToString(),
            _ => throw new InvalidCastException("PG TIMESTAMPTZ input requires a UTC timestamp or explicit-offset instant.")
        };
        if (name == "time") return value switch
        {
            TimeSpan time => PgTimeText.Format(time),
#if NET6_0_OR_GREATER
            TimeOnly time => PgTimeText.Format(time.ToTimeSpan()),
#endif
            _ => throw new InvalidCastException("PG TIME input requires TimeSpan or a supported TimeOnly value.")
        };
        if (name == "date") return value switch
        {
            KingbaseDate date => date.ToString(),
            DateTime date => KingbaseDate.FromDateTime(date).ToString(),
#if NET6_0_OR_GREATER
            DateOnly date => KingbaseDate.FromDateOnly(date).ToString(),
#endif
            _ => throw new InvalidCastException("PG DATE input requires an exact calendar date value.")
        };
        if (value is KingbaseInet inet)
        {
            if (NetworkFamily(oid) != 1)
                throw new InvalidCastException("KingbaseInet input requires an inet or cidr parameter type.");
            ValidateText(inet.Text);
            return inet.Text;
        }
        if (value is KingbaseMacAddress mac)
        {
            if (NetworkFamily(oid) != 2)
                throw new InvalidCastException("KingbaseMacAddress input requires a macaddr or macaddr8 parameter type.");
            ValidateText(mac.Text);
            return mac.Text;
        }
        if (value is KingbaseCursor cursor)
        {
            var type = _catalog.ByOid[oid];
            if (type.Namespace != "pg_catalog" || type.Name != "refcursor")
                throw new InvalidCastException("KingbaseCursor input requires a refcursor parameter type.");
            ValidateText(cursor.Name);
            return cursor.Name;
        }
        if (value.GetType() != clrType) throw new InvalidCastException("PG scalar input requires its exact mapped CLR type.");
        var text = name switch
        {
            "bool" => (bool)value ? "t" : "f",
            "sqlserver_bit" => (bool)value ? "1" : "0",
            "bit" or "varbit" => EncodeBits((BitArray)value),
            "mysql_bit" => PgMySqlBit.EncodeText((BitArray)value),
            // sys.binary/sys.varbinary accept the same 0x-prefixed hex literal that their output produces.
            "binary" or "varbinary" => EncodePrefixedBytes((byte[])value),
            "float4" => EncodeFloating((float)value),
            "float8" => EncodeFloating((double)value),
            "numeric" => KingbaseNumeric.FromDecimal((decimal)value).ToString(),
            "money" or "sqlserver_money" => ((decimal)value).ToString(CultureInfo.InvariantCulture),
            "uuid" => ((Guid)value).ToString("D"),
            "bytea" => EncodeBytes((byte[])value),
            "timetz" => ((KingbaseTimeTz)value).ToString(),
            "sbyte" or "byte" or "int2" or "int4" or "int8" or "oid" or "uint4" or "uint8" or "xid" or "cid" or "xid8" => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
            _ => (string)value
        };
        ValidateText(text);
        if (name == "char") ValidateInternalChar(text);
        return text;
    }

    // Declared composite input quotes every non-NULL field text; a doubled quote or backslash stays inside the field.
    static string EncodeComposite(string?[] fields)
    {
        var text = new StringBuilder("(");
        for (var i = 0; i < fields.Length; i++)
        {
            if (i != 0) text.Append(',');
            if (fields[i] is not { } field) continue;
            ValidateText(field);
            text.Append('"');
            foreach (var c in field)
            {
                if (c is '"' or '\\') text.Append(c);
                text.Append(c);
            }
            text.Append('"');
        }
        return text.Append(')').ToString();
    }

    // PG vectors are space-separated lists, not brace arrays: an empty vector has empty text and no NULL element.
    static string EncodeVector<T>(T[] values) where T : IFormattable
    {
        var parts = new string[values.Length];
        for (var i = 0; i < values.Length; i++) parts[i] = values[i].ToString(null, CultureInfo.InvariantCulture);
        return string.Join(" ", parts);
    }

    static string[] SplitVector(string text)
    {
        if (text.Length == 0) return [];
        var parts = text.Split(' ');
        foreach (var part in parts) if (part.Length == 0) throw InvalidText();
        return parts;
    }

    static short[] DecodeInt2Vector(string text)
    {
        var parts = SplitVector(text);
        var values = new short[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            ValidateNumber(parts[i], integer: true);
            if (!short.TryParse(parts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)) throw OutOfRange();
            values[i] = value;
        }
        return values;
    }

    static uint[] DecodeOidVector(string text)
    {
        var parts = SplitVector(text);
        var values = new uint[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            ValidateNumber(parts[i], integer: true);
            if (parts[i][0] == '-') throw InvalidText();
            if (!uint.TryParse(parts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)) throw OutOfRange();
            values[i] = value;
        }
        return values;
    }

    (string Name, Type ClrType) Resolve(uint oid)
    {
        // Array types are identified by their catalog category: KingbaseES reports pg_catalog.name with element type "char",
        // so a nonzero typelem alone does not mean the type is an array.
        if (!_catalog.ByOid.TryGetValue(oid, out var type)) throw Unsupported();
        // int2vector and oidvector also report category A, but their server text is a space-separated list.
        if (type.Kind == 'b' && type.Namespace == "pg_catalog" && type.Name == "int2vector") return ("int2vector", typeof(short[]));
        if (type.Kind == 'b' && type.Namespace == "pg_catalog" && type.Name == "oidvector") return ("oidvector", typeof(uint[]));
        // An array keeps the element's codec, and its CLR type is the element's one-dimensional array.
        if (type.Category == 'A')
        {
            if (type.ElementTypeOid == 0 || type.ElementTypeOid == oid) throw Unsupported();
            var element = Resolve(type.ElementTypeOid).ClrType;
            return ("array", element.MakeArrayType());
        }
        // Functions such as pg_sleep expose a void result whose text form is the empty string.
        if (type.Kind == 'p' && (type.Name == "void" || oid == VoidOid)) return ("text", typeof(string));
        // An anonymous record and a declared composite both expose their field texts.
        if (type.Kind == 'p' && (type.Name == "record" || oid == RecordOid)) return ("record", typeof(string[]));
        if (type.Kind == 'c') return ("record", typeof(string[]));
        // A catalogued range keeps the server's bracket grammar as boundary texts and inclusivity flags.
        if (type.Kind == 'r') return ("range", typeof(KingbaseRange));
        if (type.Kind == 'm') return ("multirange", typeof(KingbaseMultirange));
        if (!Supported(type)) throw Unsupported();
        // Enum and SET values are their server text form; the server owns the label vocabulary, including empty labels.
        if (type.Kind is 'e' or 's') return ("text", typeof(string));
        // A dynamic domain borrows its catalogued base codec; a native alias keeps text until its spec proves a codec.
        var codec = EffectiveCodec(type);
        if (codec is "sbyte" or "byte" or "uint4" or "uint8" or "int16" && type.Category != 'N') throw Unsupported();
        if (codec is "bit" or "varbit" && type.Category != 'V') throw Unsupported();
        if (codec == "mysql_bit" && type.Category != 'V') throw Unsupported();
        if (codec is "binary" or "varbinary" && type.Category is not ('S' or 'U')) throw Unsupported();
        if (codec is "money" or "sqlserver_money" && type.Category != 'N') throw Unsupported();
        if (codec is "oracle_yminterval" or "oracle_dsinterval" && type.Category != 'T') throw Unsupported();
        if (PgNativeTemporalText.Supports(codec) && type.Category != (codec == "mysql_year" ? 'N' : 'D')) throw Unsupported();
        var (clrType, size) = codec switch
        {
            "bool" => (typeof(bool), 1),
            "sqlserver_bit" => (typeof(bool), 1),
            "bit" or "varbit" => (typeof(BitArray), -1),
            "mysql_bit" => (typeof(BitArray), -1),
            "sbyte" => (typeof(sbyte), 1),
            "byte" => (typeof(byte), 1),
            "int2" => (typeof(short), 2),
            "int4" => (typeof(int), 4),
            "int8" => (typeof(long), 8),
            "oid" => (typeof(uint), 4),
            "uint4" => (typeof(uint), 4),
            "uint8" or "xid8" => (typeof(ulong), 8),
            "jsonpath" => (typeof(string), -1),
            "pg_lsn" => (typeof(string), 8),
            "point" => (typeof(string), 16),
            "line" => (typeof(string), 24),
            "lseg" or "box" => (typeof(string), 32),
            "circle" => (typeof(string), 24),
            "path" or "polygon" => (typeof(string), -1),
            "tsvector" => (typeof(string), -1),
            "tsquery" => (typeof(string), -1),
            "multirange" => (typeof(KingbaseMultirange), -1),
            "int16" => (typeof(BigInteger), 16),
            "float4" => (typeof(float), 4),
            "float8" => (typeof(double), 8),
            "numeric" => (typeof(decimal), -1),
            "money" or "sqlserver_money" => (typeof(decimal), 8),
            "date" => (typeof(DateTime), 4),
            "sqlserver_date" or "mysql_date" => (typeof(DateTime), 4),
            "oracle_date" or "sqlserver_datetime" or "sqlserver_datetime2" or "sqlserver_smalldatetime" or "mysql_datetime" or "mysql_timestamp" => (typeof(DateTime), 8),
            "sqlserver_time" or "mysql_time" => (typeof(TimeSpan), 8),
            "mysql_year" => (typeof(int), 4),
            "time" => (typeof(TimeSpan), 8),
            "timetz" => (typeof(KingbaseTimeTz), 12),
            "timestamp" or "timestamptz" => (typeof(DateTime), 8),
            "interval" => (typeof(KingbaseInterval), 16),
            "oracle_yminterval" => (typeof(KingbaseIntervalYm), 16),
            "oracle_dsinterval" => (typeof(KingbaseIntervalDs), 16),
            "uuid" => (typeof(Guid), 16),
            "bytea" => (typeof(byte[]), -1),
            // sys.binary/sys.varbinary present their bytes as 0x-prefixed hex in text format.
            "binary" or "varbinary" => (typeof(byte[]), -1),
            "text" or "varchar" or "bpchar" or "json" or "jsonb" or "xml" => (typeof(string), -1),
            "name" => (typeof(string), 64),
            "char" => (typeof(string), 1),
            "regproc" or "regprocedure" or "regoper" or "regoperator" or "regclass" or "regcollation" or "regtype" or "regconfig" or
                "regdictionary" or "regnamespace" or "regrole" => (typeof(string), 4),
            "xid" or "cid" => (typeof(uint), 4),
            // A catalogued type without a codec keeps the explicit text path; binary formats stay unsupported.
            _ => (typeof(string), type.Size)
        };
        if (type.Size != size) throw Unsupported();
        return (codec, clrType);
    }

    object DecodeRange(uint oid, string text, string? dateStyle, string? intervalStyle)
    {
        var range = KingbaseRange.Parse(text);
        if (range.IsEmpty || !_catalog.ByOid.TryGetValue(oid, out var rangeType) || rangeType.RangeSubtypeOid == 0 ||
            !_catalog.ByOid.TryGetValue(rangeType.RangeSubtypeOid, out var subtype) || subtype.Kind == 'r') return range;
        object? lower = range.Lower is null ? null : Decode(subtype.Oid, range.Lower, dateStyle, intervalStyle);
        object? upper = range.Upper is null ? null : Decode(subtype.Oid, range.Upper, dateStyle, intervalStyle);
        return range.WithTypedBounds(lower, upper);
    }

    // PG array text: {a,"b c",NULL}. A nested brace would be a multi-dimensional value, which one CLR array cannot hold.
    object DecodeArray(uint oid, string text, string? dateStyle = null, string? intervalStyle = null)
    {
        var elementOid = _catalog.ByOid[oid].ElementTypeOid;
        var element = Resolve(elementOid).ClrType;
        // A declared dimension header is validated against the shape; the CLR array stays zero-based.
        var bounds = ParseArrayBounds(text, out var body);
        var position = 0;
        var values = ParseArrayBody(body, ref position, elementOid, element, dateStyle, intervalStyle, 0);
        if (position != body.Length) throw InvalidText();
        if (bounds.Count != 0)
        {
            if (bounds.Count != values.Rank) throw InvalidText();
            for (var i = 0; i < bounds.Count; i++)
                if ((long)bounds[i].Upper - bounds[i].Lower + 1 != values.GetLength(i)) throw InvalidText();
        }
        return values;
    }

    Array ParseArrayBody(string text, ref int position, uint elementOid, Type elementType,
        string? dateStyle, string? intervalStyle, int depth)
    {
        if (depth > 32 || position >= text.Length || text[position] != '{') throw InvalidText();
        position++;
        if (position < text.Length && text[position] == '}')
        {
            position++;
            return Array.CreateInstance(elementType, 0);
        }
        var items = new List<object?>();
        int[]? childLengths = null;
        var rank = 0;
        while (true)
        {
            if (position >= text.Length) throw InvalidText();
            if (text[position] == '{')
            {
                var child = ParseArrayBody(text, ref position, elementOid, elementType, dateStyle, intervalStyle, depth + 1);
                if (rank == 0)
                {
                    rank = child.Rank + 1;
                    childLengths = new int[child.Rank];
                    for (var i = 0; i < child.Rank; i++) childLengths[i] = child.GetLength(i);
                }
                else
                {
                    if (child.Rank != rank - 1 || childLengths is null) throw InvalidText();
                    for (var i = 0; i < child.Rank; i++) if (child.GetLength(i) != childLengths[i]) throw InvalidText();
                }
                items.Add(child);
            }
            else
            {
                if (rank != 0) throw InvalidText();
                items.Add(ParseArrayToken(text, ref position, elementOid, elementType, dateStyle, intervalStyle));
            }
            if (position >= text.Length) throw InvalidText();
            if (text[position] == ',') { position++; continue; }
            if (text[position] == '}') { position++; break; }
            throw InvalidText();
        }
        if (rank == 0)
        {
            var values = Array.CreateInstance(elementType, items.Count);
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is not { } item)
                {
                    if (elementType.IsValueType) throw new NotSupportedException("A NULL array element requires a reference element type.");
                    continue;
                }
                values.SetValue(item, i);
            }
            return values;
        }
        var lengths = new int[rank];
        lengths[0] = items.Count;
        for (var i = 1; i < rank; i++) lengths[i] = childLengths![i - 1];
        var result = Array.CreateInstance(elementType, lengths);
        for (var i = 0; i < items.Count; i++) CopyNested((Array)items[i]!, result, i, childLengths!);
        return result;
    }

    static bool AllowsNull(Type elementType) =>
        !elementType.IsValueType || Nullable.GetUnderlyingType(elementType) is not null;

    static void ValidateArrayBounds(List<(int Lower, int Upper)> bounds, Array values)
    {
        if (bounds.Count == 0) return;
        if (bounds.Count != values.Rank) throw InvalidText();
        for (var i = 0; i < bounds.Count; i++)
            if ((long)bounds[i].Upper - bounds[i].Lower + 1 != values.GetLength(i)) throw InvalidText();
    }

    Array ParseProviderArrayBody(string text, ref int position, Type elementType, Func<string, object?> decode, int depth)
    {
        if (depth > 32 || position >= text.Length || text[position] != '{') throw InvalidText();
        position++;
        if (position < text.Length && text[position] == '}')
        {
            position++;
            return Array.CreateInstance(elementType, 0);
        }
        var items = new List<object?>();
        int[]? childLengths = null;
        var rank = 0;
        while (true)
        {
            if (position >= text.Length) throw InvalidText();
            if (text[position] == '{')
            {
                var child = ParseProviderArrayBody(text, ref position, elementType, decode, depth + 1);
                if (rank == 0)
                {
                    rank = child.Rank + 1;
                    childLengths = new int[child.Rank];
                    for (var i = 0; i < child.Rank; i++) childLengths[i] = child.GetLength(i);
                }
                else
                {
                    if (child.Rank != rank - 1 || childLengths is null) throw InvalidText();
                    for (var i = 0; i < child.Rank; i++) if (child.GetLength(i) != childLengths[i]) throw InvalidText();
                }
                items.Add(child);
            }
            else
            {
                if (rank != 0) throw InvalidText();
                items.Add(ParseProviderArrayToken(text, ref position, elementType, decode));
            }
            if (position >= text.Length) throw InvalidText();
            if (text[position] == ',') { position++; continue; }
            if (text[position] == '}') { position++; break; }
            throw InvalidText();
        }
        if (rank == 0)
        {
            var values = Array.CreateInstance(elementType, items.Count);
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is not { } item)
                {
                    if (!AllowsNull(elementType)) throw new NotSupportedException("A NULL array element requires a nullable or reference element type.");
                    continue;
                }
                values.SetValue(item, i);
            }
            return values;
        }
        var lengths = new int[rank];
        lengths[0] = items.Count;
        for (var i = 1; i < rank; i++) lengths[i] = childLengths![i - 1];
        var result = Array.CreateInstance(elementType, lengths);
        for (var i = 0; i < items.Count; i++) CopyNested((Array)items[i]!, result, i, childLengths!);
        return result;
    }

    object? ParseProviderArrayToken(string text, ref int position, Type elementType, Func<string, object?> decode)
    {
        if (text[position] == '"')
        {
            position++;
            var value = new StringBuilder();
            var closed = false;
            while (position < text.Length)
            {
                var c = text[position++];
                if (c == '\\')
                {
                    if (position >= text.Length) throw InvalidText();
                    value.Append(text[position++]);
                }
                else if (c == '"') { closed = true; break; }
                else value.Append(c);
            }
            if (!closed) throw InvalidText();
            return decode(value.ToString());
        }
        var start = position;
        while (position < text.Length && text[position] != ',' && text[position] != '}')
        {
            if (text[position] == '{' || text[position] == '"') throw InvalidText();
            position++;
        }
        var token = text.Substring(start, position - start);
        if (token.Length == 0 || token == "NULL")
        {
            if (!AllowsNull(elementType)) throw new NotSupportedException("A NULL array element requires a nullable or reference element type.");
            return null;
        }
        return decode(token);
    }

    object? ParseArrayToken(string text, ref int position, uint elementOid, Type elementType,
        string? dateStyle, string? intervalStyle)
    {
        if (text[position] == '"')
        {
            position++;
            var value = new StringBuilder();
            var closed = false;
            while (position < text.Length)
            {
                var c = text[position++];
                if (c == '\\')
                {
                    if (position >= text.Length) throw InvalidText();
                    value.Append(text[position++]);
                }
                else if (c == '"') { closed = true; break; }
                else value.Append(c);
            }
            if (!closed) throw InvalidText();
            return Decode(elementOid, value.ToString(), dateStyle, intervalStyle);
        }
        var start = position;
        while (position < text.Length && text[position] != ',' && text[position] != '}')
        {
            if (text[position] == '{' || text[position] == '"') throw InvalidText();
            position++;
        }
        var token = text.Substring(start, position - start);
        if (token.Length == 0 || token == "NULL")
        {
            if (elementType.IsValueType) throw new NotSupportedException("A NULL array element requires a reference element type.");
            return null;
        }
        return Decode(elementOid, token, dateStyle, intervalStyle);
    }

    static void CopyNested(Array source, Array target, int firstIndex, int[] childLengths)
    {
        var rank = childLengths.Length;
        var sourceIndices = new int[rank];
        var targetIndices = new int[rank + 1];
        for (var flat = 0; flat < source.Length; flat++)
        {
            var value = flat;
            for (var i = rank - 1; i >= 0; i--)
            {
                sourceIndices[i] = value % childLengths[i];
                value /= childLengths[i];
            }
            targetIndices[0] = firstIndex;
            Array.Copy(sourceIndices, 0, targetIndices, 1, rank);
            target.SetValue(source.GetValue(sourceIndices), targetIndices);
        }
    }

    string EncodeArray(uint oid, object value)
    {
        if (value is not Array array || array.Rank is < 1 or > 6) throw Unsupported();
        var elementOid = _catalog.ByOid[oid].ElementTypeOid;
        var indices = new int[array.Rank];
        var text = EncodeArrayDimension(array, elementOid, indices, 0);
        ValidateText(text);
        return text;
    }

    string EncodeArrayDimension(Array array, uint elementOid, int[] indices, int dimension)
    {
        if (dimension == array.Rank)
        {
            var item = array.GetValue(indices);
            if (item is null or DBNull) return "NULL";
            var element = Encode(elementOid, item) ?? throw Unsupported();
            var quoted = new StringBuilder(element.Length + 2).Append('"');
            foreach (var c in element)
            {
                if (c is '"' or '\\') quoted.Append('\\');
                quoted.Append(c);
            }
            return quoted.Append('"').ToString();
        }
        var parts = new string[array.GetLength(dimension)];
        for (var i = 0; i < parts.Length; i++)
        {
            indices[dimension] = i;
            parts[i] = EncodeArrayDimension(array, elementOid, indices, dimension + 1);
        }
        return "{" + string.Join(",", parts) + "}";
    }

    // PG array text carries one '[lower:upper]' per dimension before '=' when a lower bound is not 1.
    // The driver exposes zero-based CLR arrays, so the header is validated for shape and dropped.
    static List<(int Lower, int Upper)> ParseArrayBounds(string text, out string body)
    {
        var bounds = new List<(int Lower, int Upper)>();
        var position = 0;
        while (position < text.Length && text[position] == '[')
        {
            var close = text.IndexOf(']', position);
            var colon = text.IndexOf(':', position);
            if (close < 0 || colon < 1 || colon > close) throw InvalidText();
            var lower = ReadBound(text, position + 1, colon);
            var upper = ReadBound(text, colon + 1, close);
            bounds.Add((lower, upper));
            position = close + 1;
        }
        if (bounds.Count != 0)
        {
            if (position >= text.Length || text[position] != '=') throw InvalidText();
            position++;
        }
        body = text.Substring(position);
        if (body.Length < 2 || body[0] != '{' || body[body.Length - 1] != '}') throw InvalidText();
        return bounds;

        static int ReadBound(string text, int start, int end)
        {
            var negative = text[start] == '-';
            if (negative || text[start] == '+') start++;
            if (end == start) throw InvalidText();
            long value = 0;
            for (var i = start; i < end; i++)
            {
                if (text[i] is < '0' or > '9') throw InvalidText();
                value = value * 10 + (text[i] - '0');
                if (value > 2147483648L) throw InvalidText();
            }
            value = negative ? -value : value;
            if (value is < int.MinValue or > int.MaxValue) throw InvalidText();
            return (int)value;
        }
    }

    static (string Body, int? Lower, int? Upper) StripArrayBounds(string text)
    {
        if (text.Length == 0 || text[0] != '[') return (text, null, null);
        var close = text.IndexOf(']');
        var colon = text.IndexOf(':');
        if (close < 0 || colon < 1 || colon > close) throw InvalidText();
        if (close + 1 < text.Length && text[close + 1] == '[')
            throw new NotSupportedException("A multi-dimensional array value is unsupported.");
        if (close + 1 >= text.Length || text[close + 1] != '=') throw InvalidText();
        var lower = ReadBound(text, 1, colon);
        var upper = ReadBound(text, colon + 1, close);
        return (text.Substring(close + 2), lower, upper);

        static int ReadBound(string text, int start, int end)
        {
            var negative = text[start] == '-';
            if (negative || text[start] == '+') start++;
            if (end == start) throw InvalidText();
            long value = 0;
            for (var i = start; i < end; i++)
            {
                if (text[i] is < '0' or > '9') throw InvalidText();
                value = value * 10 + (text[i] - '0');
                if (value > 2147483648L) throw InvalidText();
            }
            value = negative ? -value : value;
            if (value is < int.MinValue or > int.MaxValue) throw InvalidText();
            return (int)value;
        }
    }

    void ValidateDeclaredLabels(uint oid, string text)
    {
        for (var depth = 0; depth < 32 && _catalog.ByOid.TryGetValue(oid, out var type); depth++)
        {
            if (type.Kind is 'e' or 's') { ValidateDeclaredLabels(type, text); return; }
            if (type.Kind != 'd' || type.BaseTypeOid == 0) return;
            oid = type.BaseTypeOid;
        }
    }

    static void ValidateDeclaredLabels(PgTypeDescription type, string text)
    {
        if (type.EnumLabels is not { } labels) return;
        if (type.Kind == 's')
        {
            if (text.Length == 0) return;
            foreach (var label in text.Split(','))
                if (Array.IndexOf(labels, label) < 0) throw InvalidText();
            return;
        }
        if (Array.IndexOf(labels, text) < 0) throw InvalidText();
    }

    internal static string?[] SplitArray(string text)
    {
        if (text.Length < 2 || text[0] != '{' || text[text.Length - 1] != '}') throw InvalidText();
        if (text.Length == 2) return [];
        var fields = new List<string?>();
        var current = new StringBuilder();
        var quoted = false;
        var wasQuoted = false;
        for (var i = 1; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '\\')
                {
                    if (++i >= text.Length) throw InvalidText();
                    current.Append(text[i]);
                }
                else if (c == '"') quoted = false;
                else current.Append(c);
                continue;
            }
            switch (c)
            {
                case '"': quoted = true; wasQuoted = true; continue;
                case '{': throw new NotSupportedException("A multi-dimensional array value is unsupported.");
                case ',':
                case '}':
                    fields.Add(wasQuoted ? current.ToString() : current.Length == 0 || current.ToString() == "NULL" ? null : current.ToString());
                    current.Clear();
                    wasQuoted = false;
                    if (c == '}') { if (i != text.Length - 1) throw InvalidText(); return fields.ToArray(); }
                    continue;
                default: current.Append(c); continue;
            }
        }
        throw InvalidText();
    }

    // PG composite text: (1,"a b",). A quoted field keeps its text; an empty unquoted field is NULL.
    static string?[] SplitComposite(string text)
    {
        if (text.Length < 2 || text[0] != '(' || text[text.Length - 1] != ')') throw InvalidText();
        if (text.Length == 2) return [];
        var fields = new List<string?>();
        var current = new StringBuilder();
        var quoted = false;
        var wasQuoted = false;
        for (var i = 1; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { current.Append('"'); i++; }
                    else quoted = false;
                }
                else if (c == '\\' && i + 1 < text.Length) current.Append(text[++i]);
                else current.Append(c);
                continue;
            }
            switch (c)
            {
                case '"': quoted = true; wasQuoted = true; continue;
                case ',':
                case ')':
                    fields.Add(wasQuoted ? current.ToString() : current.Length == 0 ? null : current.ToString());
                    current.Clear();
                    wasQuoted = false;
                    if (c == ')') { if (i != text.Length - 1) throw InvalidText(); return fields.ToArray(); }
                    continue;
                default: current.Append(c); continue;
            }
        }
        throw InvalidText();
    }

    bool Supported(PgTypeDescription type) => type.Kind switch
    {
        'b' => type.BaseTypeOid == 0,
        // The catalog loader validates the enum/SET layout; their wire form is the server text form.
        'e' or 's' => true,
        // A catalogued multirange keeps the explicit text path; a domain needs a catalogued base.
        'm' => type.BaseTypeOid == 0,
        'd' => SupportedNativeDomain(type) || (_catalog.ByOid.TryGetValue(type.BaseTypeOid, out var domainBase) &&
            domainBase.Kind is 'b' or 'd' or 'e' or 's'),
        _ => false
    };

    bool SupportedNativeDomain(PgTypeDescription type)
    {
        var lob = type.Name is "blob" or "clob" or "nclob";
        var key = type.CodecName switch { "oracle_date" when type.Name == "date" => "pg_catalog.timestamp", "mysql_year" when type.Name == "year" => "pg_catalog.int4",
            "bytea" when type.Name == "blob" => "pg_catalog.bytea", "text" when type.Name is "clob" or "nclob" => "pg_catalog.text", _ => null };
        return key is not null && (type.Namespace == "sys" || (lob && type.Namespace == "pg_catalog")) && type.Kind == 'd' && _catalog.ByName.TryGetValue(key, out var baseType) &&
            type.BaseTypeOid == baseType.Oid && baseType.Kind == 'b' && baseType.BaseTypeOid == 0 && baseType.ElementTypeOid == 0 && baseType.Size == type.Size && baseType.Category == type.Category;
    }

    static void ValidateWide(BigInteger value)
    {
        if (value < -(BigInteger.One << 127) || value >= (BigInteger.One << 127)) throw OutOfRange();
    }

    static string EncodeBits(BitArray bits)
    {
        ValidateBitLength(bits);
        var chars = new char[bits.Length];
        for (var i = 0; i < chars.Length; i++) chars[i] = bits[i] ? '1' : '0';
        return new string(chars);
    }

    static BitArray PadMySqlBit(BitArray bits, int typeModifier)
    {
        if (typeModifier > MaxTextBytes) throw TooLarge();
        if (typeModifier <= bits.Length) return bits;
        var padded = new BitArray(typeModifier);
        var offset = typeModifier - bits.Length;
        for (var i = 0; i < bits.Length; i++) padded[offset + i] = bits[i];
        return padded;
    }

    internal static void ValidateBitLength(BitArray bits)
    {
        if (bits.Length > MaxTextBytes) throw TooLarge();
    }

    internal static void RequireIsoDateStyle(string? style)
    {
        if (style is not ("ISO, MDY" or "ISO, DMY" or "ISO, YMD"))
            throw new NotSupportedException("PG calendar results require a confirmed ISO DateStyle.");
    }

    static void ValidateText(string text)
    {
        if (text.Length > MaxTextBytes) throw TooLarge();
        if (text.IndexOf('\0') >= 0) throw InvalidText();
        try { if (PgBinary.Utf8.GetByteCount(text) > MaxTextBytes) throw TooLarge(); }
        catch (EncoderFallbackException) { throw InvalidText(); }
    }

    // The catalog's internal "char" type is one ASCII byte. Its text form is that byte, except that the zero byte
    // renders as the empty string; catalog columns such as pg_attribute.attidentity use it.
    static void ValidateInternalChar(string text)
    {
        if (text.Length > 1 || (text.Length == 1 && text[0] > 127)) throw InvalidText();
    }

    // Return whether the significand is nonzero, independently of exponent digits.
    static bool ValidateNumber(string text, bool integer = false)
    {
        var index = text.Length != 0 && (text[0] == '-' || text[0] == '+') ? 1 : 0;
        var digits = 0;
        var nonzero = false;
        ReadDigits();
        if (!integer && index < text.Length && text[index] == '.') { index++; ReadDigits(); }
        if (digits == 0) throw InvalidText();
        if (!integer && index < text.Length && (text[index] == 'e' || text[index] == 'E'))
        {
            index++;
            if (index < text.Length && (text[index] == '-' || text[index] == '+')) index++;
            var start = index;
            while (index < text.Length && text[index] >= '0' && text[index] <= '9') index++;
            if (index == start) throw InvalidText();
        }
        if (index != text.Length) throw InvalidText();
        return nonzero;

        void ReadDigits()
        {
            while (index < text.Length && text[index] >= '0' && text[index] <= '9')
            {
                nonzero |= text[index] != '0';
                digits++;
                index++;
            }
        }
    }

    static object DecodeFloating(string text, bool single)
    {
        if (text == "NaN") return single ? (object)float.NaN : double.NaN;
        if (text == "Infinity") return single ? (object)float.PositiveInfinity : double.PositiveInfinity;
        if (text == "-Infinity") return single ? (object)float.NegativeInfinity : double.NegativeInfinity;
        var nonzero = ValidateNumber(text);
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        if (single)
        {
            if (!float.TryParse(text, style, CultureInfo.InvariantCulture, out var value) ||
                float.IsInfinity(value) || (value == 0 && nonzero)) throw OutOfRange();
            return value == 0 && text[0] == '-' ? -0.0F : value;
        }
        else
        {
            if (!double.TryParse(text, style, CultureInfo.InvariantCulture, out var value) ||
                double.IsInfinity(value) || (value == 0 && nonzero)) throw OutOfRange();
            return value == 0 && text[0] == '-' ? -0.0D : value;
        }
    }

    static string EncodeFloating(float value) => float.IsNaN(value) ? "NaN" :
        float.IsPositiveInfinity(value) ? "Infinity" : float.IsNegativeInfinity(value) ? "-Infinity" :
        value == 0 && 1F / value == float.NegativeInfinity ? "-0" : value.ToString("R", CultureInfo.InvariantCulture);
    static string EncodeFloating(double value) => double.IsNaN(value) ? "NaN" :
        double.IsPositiveInfinity(value) ? "Infinity" : double.IsNegativeInfinity(value) ? "-Infinity" :
        value == 0 && 1D / value == double.NegativeInfinity ? "-0" : value.ToString("R", CultureInfo.InvariantCulture);

    // pg_catalog.money text uses lc_monetary formatting in the tested "C" locale: "$1,234.56" and "-$12.50".
    // Only that shape is legal, so three-digit groups are enforced instead of silently reinterpreting a foreign locale.
    static decimal DecodeMoney(string text)
    {
        if (TryDecodeLocalizedMoney(text, out var localized)) return localized;
        var negative = text.StartsWith("-", StringComparison.Ordinal);
        var body = negative ? text.Substring(1) : text;
        if (body.StartsWith("$", StringComparison.Ordinal)) body = body.Substring(1);
        var dot = body.IndexOf('.');
        var integerPart = dot < 0 ? body : body.Substring(0, dot);
        var fractionPart = dot < 0 ? string.Empty : body.Substring(dot + 1);
        if (integerPart.Length == 0 || (dot >= 0 && fractionPart.Length == 0)) throw InvalidText();
        var groups = integerPart.Split(',');
        if (groups.Length > 1 && (groups[0].Length is < 1 or > 3 || groups.Skip(1).Any(group => group.Length != 3))) throw InvalidText();
        if (groups.Any(group => group.Length == 0 || !group.All(c => c is >= '0' and <= '9'))) throw InvalidText();
        if (fractionPart.Any(c => c is not (>= '0' and <= '9'))) throw InvalidText();
        var plain = integerPart.Replace(",", string.Empty) + (dot >= 0 ? "." + fractionPart : string.Empty);
        if (!decimal.TryParse(plain, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)) throw InvalidText();
        return negative ? -value : value;
    }

    // A non-C locale's money_out normally carries its currency symbol (or code symbol such as €/£/¥),
    // so only accept those forms here; an unmarked "1.234,56" remains ambiguous and rejects.
    static bool TryDecodeLocalizedMoney(string text, out decimal result)
    {
        result = 0;
        // The dollar-prefixed C form (including its strict spacing rules) belongs to DecodeMoney.
        if (text.IndexOf('$') >= 0) return false;
        var trimmed = text.Trim();
        var negative = false;
        if (trimmed.Length >= 2 && trimmed[0] == '(' && trimmed[trimmed.Length - 1] == ')')
        {
            negative = true;
            trimmed = trimmed.Substring(1, trimmed.Length - 2).Trim();
        }
        var letterRuns = 0;
        var letterRunStart = -1;
        var letterRunEnd = -1;
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (!char.IsLetter(trimmed[i])) continue;
            var start = i;
            while (i < trimmed.Length && char.IsLetter(trimmed[i])) i++;
            letterRuns++;
            letterRunStart = start;
            letterRunEnd = i;
        }
        if (letterRuns > 1) return false;
        var hasCurrency = false;
        var cleaned = new StringBuilder(trimmed.Length);
        foreach (var c in trimmed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.CurrencySymbol) { hasCurrency = true; continue; }
            if (c is ' ' or '\t' or '\u00A0' or '\u202F' or '\'' or '\u2019') continue;
            cleaned.Append(c);
        }
        if (cleaned.Length == 0) return false;
        var body = cleaned.ToString();
        if (body.IndexOf('+') >= 0) return false;
        var minusCount = 0;
        foreach (var c in body) if (c == '-') minusCount++;
        if (minusCount > 1) return false;
        if (body.StartsWith("-", StringComparison.Ordinal)) { negative = true; body = body.Substring(1); }
        if (body.EndsWith("-", StringComparison.Ordinal)) { negative = true; body = body.Substring(0, body.Length - 1); }
        // Some locales (for example "kr") use a letter currency code instead of a symbol. Accept one bounded
        // contiguous code only at the number's edge, after an optional sign on either side.
        var leadingLetters = 0;
        while (leadingLetters < body.Length && char.IsLetter(body[leadingLetters])) leadingLetters++;
        var trailingLetters = 0;
        while (trailingLetters < body.Length && char.IsLetter(body[body.Length - 1 - trailingLetters])) trailingLetters++;
        if (leadingLetters > 0 && trailingLetters > 0) return false;
        if (leadingLetters is > 0 and <= 8)
        {
            if (letterRuns != 1 || HasNumberPart(trimmed.Substring(0, letterRunStart)) &&
                HasNumberPart(trimmed.Substring(letterRunEnd))) return false;
            hasCurrency = true;
            body = body.Substring(leadingLetters);
        }
        else if (trailingLetters is > 0 and <= 8)
        {
            if (letterRuns != 1 || HasNumberPart(trimmed.Substring(0, letterRunStart)) &&
                HasNumberPart(trimmed.Substring(letterRunEnd))) return false;
            hasCurrency = true;
            body = body.Substring(0, body.Length - trailingLetters);
        }
        if (!hasCurrency) return false;
        if (body.StartsWith("-", StringComparison.Ordinal)) { negative = true; body = body.Substring(1); }
        if (body.EndsWith("-", StringComparison.Ordinal)) { negative = true; body = body.Substring(0, body.Length - 1); }
        if (body.Length == 0 || body.IndexOf('-') >= 0) return false;
        if (body.Any(c => c is not (>= '0' and <= '9') and not '.' and not ',')) return false;
        var lastDot = body.LastIndexOf('.'); var lastComma = body.LastIndexOf(',');
        char? decimalSeparator = null;
        if (lastDot >= 0 && lastComma >= 0) decimalSeparator = lastDot > lastComma ? '.' : ',';
        else if (lastDot >= 0 && (body.Split('.').Length == 2 && body.Length - lastDot - 1 != 3)) decimalSeparator = '.';
        else if (lastComma >= 0 && (body.Split(',').Length == 2 && body.Length - lastComma - 1 != 3)) decimalSeparator = ',';
        var integerPart = body; var fractionPart = string.Empty;
        if (decimalSeparator is { } separator)
        {
            var cut = separator == '.' ? lastDot : lastComma;
            if (body.IndexOf(separator, cut + 1) >= 0) return false;
            integerPart = body.Substring(0, cut); fractionPart = body.Substring(cut + 1);
            if (integerPart.Length == 0 || fractionPart.Length == 0 || fractionPart.Any(c => c is not (>= '0' and <= '9'))) return false;
        }
        var grouping = decimalSeparator == '.' ? ',' : decimalSeparator == ',' ? '.' : '\0';
        if (integerPart.Any(c => c is not (>= '0' and <= '9') && c != grouping)) return false;
        if (grouping != '\0' && integerPart.IndexOf(grouping) >= 0)
        {
            var groups = integerPart.Split(grouping);
            if (groups.Length < 2 || groups[0].Length is < 1 or > 3 || groups.Skip(1).Any(g => g.Length != 3)) return false;
        }
        if (integerPart.Length == 0 || integerPart.Any(c => c is not (>= '0' and <= '9') && c != grouping)) return false;
        var plain = integerPart.Replace(grouping == '\0' ? " " : grouping.ToString(), string.Empty) +
            (fractionPart.Length > 0 ? "." + fractionPart : string.Empty);
        if (!decimal.TryParse(plain, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)) return false;
        result = negative ? -value : value;
        return true;
    }

    static bool HasNumberPart(string text)
    {
        foreach (var c in text)
            if (c is (>= '0' and <= '9') or '.' or ',') return true;
        return false;
    }

    // SQL Server mode's sys.money text is its own numeric form with four fractional digits.
    static decimal DecodePlainMoney(string text)
    {
        if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)) throw InvalidText();
        return value;
    }
    // sys.binary/sys.varbinary text results are "0x" plus the stored bytes as hex; nothing else is legal.
    static string EncodePrefixedBytes(byte[] bytes)
    {
        const string digits = "0123456789abcdef";
        var chars = new char[2 + bytes.Length * 2];
        chars[0] = '0'; chars[1] = 'x';
        for (var i = 0; i < bytes.Length; i++)
        {
            chars[2 + i * 2] = digits[bytes[i] >> 4];
            chars[3 + i * 2] = digits[bytes[i] & 15];
        }
        return new string(chars);
    }
    static byte[] DecodePrefixedBytes(string text)
    {
        if (text.Length < 2 || text[0] != '0' || (text[1] != 'x' && text[1] != 'X') || (text.Length - 2) % 2 != 0) throw InvalidText();
        var bytes = new byte[(text.Length - 2) / 2];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)((Hex(text[2 + i * 2]) << 4) | Hex(text[3 + i * 2]));
        return bytes;
    }
    static byte[] DecodeBytes(string text)
    {
        if (text.StartsWith("\\x", StringComparison.Ordinal))
        {
            if (text.Length % 2 != 0) throw InvalidText();
            var bytes = new byte[(text.Length - 2) / 2];
            for (var i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)((Hex(text[2 + i * 2]) << 4) | Hex(text[3 + i * 2]));
            return bytes;
        }
        var output = new byte[text.Length];
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c > 127) throw InvalidText();
            if (c != '\\') { output[count++] = (byte)c; continue; }
            if (++i >= text.Length) throw InvalidText();
            if (text[i] == '\\') { output[count++] = 92; continue; }
            if (i + 2 >= text.Length || text[i] < '0' || text[i] > '3' ||
                text[i + 1] < '0' || text[i + 1] > '7' || text[i + 2] < '0' || text[i + 2] > '7') throw InvalidText();
            output[count++] = (byte)(((text[i] - '0') << 6) | ((text[i + 1] - '0') << 3) | (text[i + 2] - '0'));
            i += 2;
        }
        if (count != output.Length) Array.Resize(ref output, count);
        return output;
    }

    static int Hex(char c) => c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 :
        c >= 'A' && c <= 'F' ? c - 'A' + 10 : throw InvalidText();

    static string EncodeBytes(byte[] bytes)
    {
        if (bytes.Length > (MaxTextBytes - 2) / 2) throw TooLarge();
        const string hex = "0123456789abcdef";
        var text = new char[2 + bytes.Length * 2];
        text[0] = '\\'; text[1] = 'x';
        for (var i = 0; i < bytes.Length; i++)
        {
            text[2 + i * 2] = hex[bytes[i] >> 4];
            text[3 + i * 2] = hex[bytes[i] & 15];
        }
        return new string(text);
    }

    static FormatException InvalidText() => new("Invalid PG scalar text.");
    static OverflowException OutOfRange() => new("PG scalar value is outside the CLR range.");
    static ArgumentOutOfRangeException TooLarge() => new("value", "PG scalar text exceeds the bounded value limit.");
    static NotSupportedException Unsupported() => new("No scalar text codec is available for this PG catalog type.");
}
