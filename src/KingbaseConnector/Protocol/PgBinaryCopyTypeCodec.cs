using System.Globalization;
using System.Text;

namespace KingbaseConnector.Protocol;

// Typed binary COPY for catalog-named complex columns. The wire field payload is the same binary
// layout used by PG binary results, so scalar leaves reuse PgBinaryCopyCodec's scalar codecs.
internal static class PgBinaryCopyTypeCodec
{
    const int MaxDepth = 32;
    const int MaxArrayElements = 1024 * 1024;
    const uint UnknownOid = 705;
    static readonly HashSet<string> Scalar = new(StringComparer.Ordinal)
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

    internal static uint[] ResolveNames(PgTypeCatalog catalog, IReadOnlyList<string> names)
    {
        if (names is null) throw new ArgumentNullException(nameof(names));
        if (names.Count > 1024) throw new ArgumentException("Binary COPY supports at most 1024 columns.", nameof(names));
        var oids = new uint[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i]?.Trim();
            if (string.IsNullOrEmpty(name) || !TryFind(catalog, name!, out var type))
                throw new NotSupportedException("The binary COPY column type is unavailable in the actual catalog: " + names[i]);
            EnsureSupported(catalog, type, 0);
            oids[i] = type.Oid;
        }
        return oids;
    }

    static bool TryFind(PgTypeCatalog catalog, string name, out PgTypeDescription type)
    {
        type = null!;
        if (catalog.ByName.TryGetValue(name, out var found)) { type = found; return true; }
        if (!name.Contains('.'))
        {
            if (catalog.ByName.TryGetValue("pg_catalog." + name, out found)) { type = found; return true; }
            if (catalog.ByName.TryGetValue("sys." + name, out found)) { type = found; return true; }
        }
        if (name.EndsWith("[]", StringComparison.Ordinal) && TryFind(catalog, name.Substring(0, name.Length - 2), out var element))
        {
            if (element.ArrayTypeOid != 0 && catalog.ByOid.TryGetValue(element.ArrayTypeOid, out found))
            { type = found; return true; }
        }
        return false;
    }

    static void EnsureSupported(PgTypeCatalog catalog, PgTypeDescription type, int depth)
    {
        if (depth > MaxDepth) throw new NotSupportedException("Binary COPY column type nesting is too deep.");
        if (type.Kind == 'd')
        {
            if (type.BaseTypeOid == 0 || !catalog.ByOid.TryGetValue(type.BaseTypeOid, out var baseType))
                throw new NotSupportedException("The binary COPY domain base type is unavailable.");
            EnsureSupported(catalog, baseType, depth + 1);
            return;
        }
        if (type.Kind is 'e' or 's') return;
        if (type.Kind == 'c')
        {
            if (type.CompositeFields is not { Length: > 0 } fields || fields.Length > 1024)
                throw new NotSupportedException("The binary COPY composite metadata is unavailable.");
            foreach (var field in fields)
            {
                if (!catalog.ByOid.TryGetValue(field.TypeOid, out var fieldType))
                    throw new NotSupportedException("The binary COPY composite field type is unavailable.");
                EnsureSupported(catalog, fieldType, depth + 1);
            }
            return;
        }
        if (type.Kind == 'r')
        {
            if (type.RangeSubtypeOid == 0 || !catalog.ByOid.TryGetValue(type.RangeSubtypeOid, out var subtype))
                throw new NotSupportedException("The binary COPY range subtype is unavailable.");
            EnsureSupported(catalog, subtype, depth + 1);
            return;
        }
        if (type.Kind == 'm')
        {
            var subtypeOid = MultirangeSubtypeOid(catalog, type);
            if (subtypeOid == 0 || !catalog.ByOid.TryGetValue(subtypeOid, out var subtype))
                throw new NotSupportedException("The binary COPY multirange subtype is unavailable.");
            EnsureSupported(catalog, subtype, depth + 1);
            return;
        }
        if (type.Category == 'A')
        {
            if (type.ElementTypeOid == 0 || !catalog.ByOid.TryGetValue(type.ElementTypeOid, out var element))
                throw new NotSupportedException("The binary COPY array element type is unavailable.");
            EnsureSupported(catalog, element, depth + 1);
            return;
        }
        var codec = new PgTextCodecs(catalog).EffectiveCodec(type);
        if (!Scalar.Contains(codec)) throw new NotSupportedException("This type has no implemented binary COPY codec.");
    }

    static bool IsVector(PgTypeDescription type) =>
        type.Kind == 'b' && type.Namespace == "pg_catalog" && type.Name is "int2vector" or "oidvector";

    internal static bool RequiresIntegerDatetimes(PgTypeCatalog catalog, IReadOnlyList<uint> oids)
    {
        foreach (var oid in oids)
            if (RequiresIntegerDatetimes(catalog, oid, 0)) return true;
        return false;
    }

    static bool RequiresIntegerDatetimes(PgTypeCatalog catalog, uint oid, int depth)
    {
        if (depth > MaxDepth || !catalog.ByOid.TryGetValue(oid, out var type)) return false;
        if (type.Kind == 'd') return RequiresIntegerDatetimes(catalog, type.BaseTypeOid, depth + 1);
        if (type.Kind == 'c') return type.CompositeFields is { } fields && fields.Any(field => RequiresIntegerDatetimes(catalog, field.TypeOid, depth + 1));
        if (type.Kind == 'r') return RequiresIntegerDatetimes(catalog, type.RangeSubtypeOid, depth + 1);
        if (type.Kind == 'm') return RequiresIntegerDatetimes(catalog, MultirangeSubtypeOid(catalog, type), depth + 1);
        if (type.Category == 'A') return RequiresIntegerDatetimes(catalog, type.ElementTypeOid, depth + 1);
        return new PgTextCodecs(catalog).EffectiveCodec(type) is "time" or "timetz" or "timestamp" or "timestamptz" or "interval";
    }

    internal static FileStream CreateTemporaryFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "kbconnector-copy-field-" + Guid.NewGuid().ToString("N") + ".tmp");
#if NET6_0_OR_GREATER
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose, BufferSize = 4096
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
#else
        return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
#endif
    }

    internal static async Task<long> WriteFieldAsync(Stream destination, PgTypeCatalog catalog, uint oid, object? value,
        long budget, CancellationToken token)
    {
        if (destination is null) throw new ArgumentNullException(nameof(destination));
        if (value is null or DBNull) throw new InvalidCastException("A non-null binary COPY field value is required.");
        if (budget < 0) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        if (!catalog.ByOid.TryGetValue(oid, out var type))
            throw new NotSupportedException("The binary COPY column type is unavailable in the session catalog.");
        if (type.Kind == 'd') return await WriteFieldAsync(destination, catalog, type.BaseTypeOid, value, budget, token).ConfigureAwait(false);
        if (type.Kind == 'c') return await WriteCompositeAsync(destination, catalog, type, value, budget, token).ConfigureAwait(false);
        if (type.Kind == 'r') return await WriteRangeAsync(destination, catalog, type, value, budget, token).ConfigureAwait(false);
        if (type.Kind == 'm')
        {
            var encoded = EncodeMultirange(catalog, type, value, budget > int.MaxValue ? int.MaxValue : (int)budget);
            if (encoded.Length > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
            await destination.WriteAsync(encoded, 0, encoded.Length, token).ConfigureAwait(false);
            return encoded.Length;
        }
        if (type.Category == 'A') return await WriteArrayAsync(destination, catalog, type, value, budget, token).ConfigureAwait(false);
        var bytes = Encode(catalog, oid, value, budget > int.MaxValue ? int.MaxValue : (int)budget);
        if (bytes is null) throw new InvalidCastException("A non-null binary COPY field value encoded as null.");
        if (bytes.Length > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        await destination.WriteAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
        return bytes.Length;
    }

    static async Task<long> WriteArrayAsync(Stream destination, PgTypeCatalog catalog, PgTypeDescription type, object value,
        long budget, CancellationToken token)
    {
        if (value is not Array array || array.Rank is < 1 or > 6)
            throw new InvalidCastException("A binary COPY array value requires a one- to six-dimensional Array.");
        var elementOid = type.ElementTypeOid;
        if (!catalog.ByOid.TryGetValue(elementOid, out _)) throw new NotSupportedException("The binary COPY array element type is unavailable.");
        if (array.Length > MaxArrayElements) throw new ArgumentException("Binary COPY array values exceed the element limit.");
        var elementClr = new PgTextCodecs(catalog).GetFieldType(elementOid);
        var lengths = new int[array.Rank];
        for (var i = 0; i < lengths.Length; i++) lengths[i] = array.GetLength(i);
        if (array.Length == 0)
        {
            var empty = new byte[12];
            PgBinary.WriteInt32(empty, 0, 0); PgBinary.WriteInt32(empty, 4, 0); PgBinary.WriteInt32(empty, 8, unchecked((int)elementOid));
            if (empty.Length > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
            await destination.WriteAsync(empty, 0, empty.Length, token).ConfigureAwait(false);
            return empty.Length;
        }
        var hasNull = false;
        for (var i = 0; i < array.Length; i++)
        {
            var item = array.GetValue(Indices(i, lengths));
            if (item is null or DBNull)
            {
                if (elementClr.IsValueType) throw new NotSupportedException("A NULL array element requires a reference element type.");
                hasNull = true;
            }
        }
        var header = new byte[12 + 8 * lengths.Length];
        PgBinary.WriteInt32(header, 0, lengths.Length); PgBinary.WriteInt32(header, 4, hasNull ? 1 : 0);
        PgBinary.WriteInt32(header, 8, unchecked((int)elementOid));
        for (var i = 0; i < lengths.Length; i++)
        {
            PgBinary.WriteInt32(header, 12 + 8 * i, lengths[i]);
            PgBinary.WriteInt32(header, 16 + 8 * i, IsVector(type) ? 0 : 1);
        }
        if (header.Length > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        await destination.WriteAsync(header, 0, header.Length, token).ConfigureAwait(false);
        long written = header.Length;
        for (var i = 0; i < array.Length; i++)
        {
            var item = array.GetValue(Indices(i, lengths));
            if (item is null or DBNull)
            {
                await WriteInt32Async(destination, -1, token).ConfigureAwait(false); written += 4;
            }
            else
            {
                var position = destination.Position;
                await WriteInt32Async(destination, 0, token).ConfigureAwait(false); written += 4;
                var count = await WriteFieldAsync(destination, catalog, elementOid, item, budget - written, token).ConfigureAwait(false);
                await PatchLengthAsync(destination, position, checked((int)count), token).ConfigureAwait(false);
                written += count;
            }
            if (written > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        }
        return written;
    }

    static async Task<long> WriteCompositeAsync(Stream destination, PgTypeCatalog catalog, PgTypeDescription type, object value,
        long budget, CancellationToken token)
    {
        if (type.CompositeFields is not { Length: > 0 } fields) throw new NotSupportedException("The binary COPY composite metadata is unavailable.");
        var values = CompositeValues(catalog, fields, value);
        if (4 > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        await WriteInt32Async(destination, fields.Length, token).ConfigureAwait(false);
        long written = 4;
        for (var i = 0; i < fields.Length; i++)
        {
            await WriteInt32Async(destination, unchecked((int)fields[i].TypeOid), token).ConfigureAwait(false); written += 4;
            var position = destination.Position;
            await WriteInt32Async(destination, 0, token).ConfigureAwait(false); written += 4;
            if (values[i] is null or DBNull)
            {
                await PatchLengthAsync(destination, position, -1, token).ConfigureAwait(false);
                continue;
            }
            var count = await WriteFieldAsync(destination, catalog, fields[i].TypeOid, values[i], budget - written, token).ConfigureAwait(false);
            await PatchLengthAsync(destination, position, checked((int)count), token).ConfigureAwait(false);
            written += count;
            if (written > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        }
        return written;
    }

    static object?[] CompositeValues(PgTypeCatalog catalog, IReadOnlyList<PgCompositeField> fields, object value)
    {
        if (value is string[] texts)
        {
            if (texts.Length != fields.Count) throw new ArgumentException("Binary COPY composite field count does not match the catalog.");
            var decoded = new object?[texts.Length];
            for (var i = 0; i < texts.Length; i++) decoded[i] = texts[i] is null ? null : DecodeText(catalog, fields[i].TypeOid, texts[i]!);
            return decoded;
        }
        if (value is KingbaseComposite composite)
        {
            if (composite.FieldCount != fields.Count) throw new ArgumentException("Binary COPY composite field count does not match the catalog.");
            var decoded = new object?[fields.Count];
            for (var i = 0; i < fields.Count; i++)
            {
                var field = composite.Fields[i];
                decoded[i] = field.Value ?? (field.Text is null ? null : DecodeText(catalog, fields[i].TypeOid, field.Text));
            }
            return decoded;
        }
        if (value is object?[] objects)
        {
            if (objects.Length != fields.Count) throw new ArgumentException("Binary COPY composite field count does not match the catalog.");
            var decoded = new object?[objects.Length];
            for (var i = 0; i < objects.Length; i++)
            {
                var item = objects[i];
                if (item is null or DBNull) continue;
                decoded[i] = item is string text && new PgTextCodecs(catalog).GetFieldType(fields[i].TypeOid) != typeof(string)
                    ? DecodeText(catalog, fields[i].TypeOid, text) : item;
            }
            return decoded;
        }
        throw new InvalidCastException("A binary COPY composite value requires String[] field texts, Object?[] values or KingbaseComposite.");
    }

    static async Task<long> WriteRangeAsync(Stream destination, PgTypeCatalog catalog, PgTypeDescription type, object value,
        long budget, CancellationToken token)
    {
        if (value is not KingbaseRange range) throw new InvalidCastException("A binary COPY range value requires KingbaseRange.");
        if (range.IsEmpty)
        {
            if (budget < 1) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
            await destination.WriteAsync(new byte[] { 0x01 }, 0, 1, token).ConfigureAwait(false);
            return 1;
        }
        if (type.RangeSubtypeOid == 0) throw new NotSupportedException("The binary COPY range subtype is unavailable.");
        var flags = 0;
        if (range.LowerInclusive) flags |= 0x02;
        if (range.UpperInclusive) flags |= 0x04;
        if (range.Lower is null) flags |= 0x08;
        if (range.Upper is null) flags |= 0x10;
        if (budget < 1) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        await destination.WriteAsync(new byte[] { (byte)flags }, 0, 1, token).ConfigureAwait(false);
        long written = 1;
        foreach (var (text, typed, isLower) in new[] { (range.Lower, range.LowerValue, true), (range.Upper, range.UpperValue, false) })
        {
            if (text is null) continue;
            var item = typed ?? DecodeText(catalog, type.RangeSubtypeOid, text);
            var position = destination.Position;
            await WriteInt32Async(destination, 0, token).ConfigureAwait(false); written += 4;
            var count = await WriteFieldAsync(destination, catalog, type.RangeSubtypeOid, item, budget - written, token).ConfigureAwait(false);
            await PatchLengthAsync(destination, position, checked((int)count), token).ConfigureAwait(false);
            written += count;
            if (written > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        }
        return written;
    }

    static async Task WriteInt32Async(Stream destination, int value, CancellationToken token)
    {
        var bytes = new byte[4]; PgBinary.WriteInt32(bytes, 0, value);
        await destination.WriteAsync(bytes, 0, 4, token).ConfigureAwait(false);
    }

    static async Task PatchLengthAsync(Stream destination, long position, int value, CancellationToken token)
    {
        var end = destination.Position; destination.Position = position;
        await WriteInt32Async(destination, value, token).ConfigureAwait(false);
        destination.Position = end;
    }

    internal static byte[]? Encode(PgTypeCatalog catalog, uint oid, object? value, int budget)
    {
        if (budget < 0) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        if (value is null or DBNull) return null;
        if (!catalog.ByOid.TryGetValue(oid, out var type))
            throw new NotSupportedException("The binary COPY column type is unavailable in the session catalog.");
        if (type.Kind == 'd') return Encode(catalog, type.BaseTypeOid, value, budget);
        if (type.Kind is 'e' or 's')
        {
            if (value is not string label) throw new InvalidCastException("A binary COPY enum/SET value requires a String.");
            var text = new PgTextCodecs(catalog).Encode(oid, label) ?? throw new InvalidCastException("Invalid enum/SET label.");
            var bytes = PgBinary.Utf8.GetBytes(text);
            if (bytes.Length > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
            return bytes;
        }
        if (type.Kind == 'c') return EncodeComposite(catalog, type, value, budget);
        if (type.Kind == 'r') return EncodeRange(catalog, type, value, budget);
        if (type.Kind == 'm') return EncodeMultirange(catalog, type, value, budget);
        if (type.Category == 'A') return EncodeArray(catalog, type, value, budget);
        var codec = new PgTextCodecs(catalog).EffectiveCodec(type);
        if (!Scalar.Contains(codec)) throw new NotSupportedException("This type has no implemented binary COPY codec.");
        return PgBinaryCopyCodec.Encode(codec, value, budget);
    }

    static byte[] EncodeArray(PgTypeCatalog catalog, PgTypeDescription type, object value, int budget)
    {
        if (value is not Array array || array.Rank is < 1 or > 6)
            throw new InvalidCastException("A binary COPY array value requires a one- to six-dimensional Array.");
        var elementOid = type.ElementTypeOid;
        if (!catalog.ByOid.TryGetValue(elementOid, out var elementType)) throw new NotSupportedException("The binary COPY array element type is unavailable.");
        if (array.Length > MaxArrayElements) throw new ArgumentException("Binary COPY array values exceed the element limit.");
        var elementClr = new PgTextCodecs(catalog).GetFieldType(elementOid);
        if (array.Length == 0)
        {
            var empty = new byte[12];
            PgBinary.WriteInt32(empty, 0, 0); PgBinary.WriteInt32(empty, 4, 0); PgBinary.WriteInt32(empty, 8, unchecked((int)elementOid));
            return empty;
        }
        var lengths = new int[array.Rank];
        for (var i = 0; i < lengths.Length; i++) lengths[i] = array.GetLength(i);
        var payloads = new byte[]?[array.Length];
        long total = 12 + 8L * array.Rank;
        var hasNull = false;
        for (var i = 0; i < array.Length; i++)
        {
            var item = array.GetValue(Indices(i, lengths));
            if (item is null or DBNull)
            {
                if (elementClr.IsValueType) throw new NotSupportedException("A NULL array element requires a reference element type.");
                hasNull = true; total += 4;
            }
            else
            {
                var bytes = Encode(catalog, elementOid, item, budget - (int)Math.Min(budget, total) - 4);
                if (bytes is null) throw new InvalidCastException("A non-null array element encoded as null.");
                payloads[i] = bytes; total += 4 + bytes.Length;
            }
            if (total > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        }
        var result = new byte[total];
        PgBinary.WriteInt32(result, 0, array.Rank); PgBinary.WriteInt32(result, 4, hasNull ? 1 : 0);
        PgBinary.WriteInt32(result, 8, unchecked((int)elementOid));
        for (var i = 0; i < lengths.Length; i++)
        {
            PgBinary.WriteInt32(result, 12 + 8 * i, lengths[i]);
            PgBinary.WriteInt32(result, 16 + 8 * i, IsVector(type) ? 0 : 1);
        }
        var offset = 12 + 8 * lengths.Length;
        for (var i = 0; i < array.Length; i++)
        {
            var bytes = payloads[i];
            PgBinary.WriteInt32(result, offset, bytes?.Length ?? -1); offset += 4;
            if (bytes is not null) { Array.Copy(bytes, 0, result, offset, bytes.Length); offset += bytes.Length; }
        }
        return result;
    }

    static byte[] EncodeComposite(PgTypeCatalog catalog, PgTypeDescription type, object value, int budget)
    {
        if (type.CompositeFields is not { Length: > 0 } fields) throw new NotSupportedException("The binary COPY composite metadata is unavailable.");
        string[]? texts = null;
        object?[]? values = null;
        if (value is string[] stringFields) texts = stringFields;
        else if (value is KingbaseComposite composite)
        {
            if (composite.FieldCount != fields.Length) throw new ArgumentException("Binary COPY composite field count does not match the catalog.");
            values = new object?[fields.Length];
            for (var i = 0; i < fields.Length; i++)
            {
                var field = composite.Fields[i];
                values[i] = field.Value ?? (field.Text is null ? null : DecodeText(catalog, fields[i].TypeOid, field.Text));
            }
        }
        else if (value is object?[] objectFields) values = objectFields;
        else throw new InvalidCastException("A binary COPY composite value requires String[] field texts, Object?[] values or KingbaseComposite.");
        if (texts is not null && texts.Length != fields.Length || values is not null && values.Length != fields.Length)
            throw new ArgumentException("Binary COPY composite field count does not match the catalog.");
        var payloads = new byte[]?[fields.Length];
        long total = 4;
        for (var i = 0; i < fields.Length; i++)
        {
            var fieldOid = fields[i].TypeOid;
            object? item;
            if (texts is not null)
            {
                var text = texts[i];
                item = text is null ? null : DecodeText(catalog, fieldOid, text);
            }
            else
            {
                item = values![i];
                if (item is null or DBNull) item = null;
                else if (item is string text && new PgTextCodecs(catalog).GetFieldType(fieldOid) != typeof(string))
                    item = DecodeText(catalog, fieldOid, text);
            }
            var bytes = Encode(catalog, fieldOid, item, budget - (int)Math.Min(budget, total) - 8);
            payloads[i] = bytes; total += 8 + (bytes?.Length ?? 0);
            if (total > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        }
        var result = new byte[total];
        PgBinary.WriteInt32(result, 0, fields.Length);
        var offset = 4;
        for (var i = 0; i < fields.Length; i++)
        {
            var bytes = payloads[i];
            PgBinary.WriteInt32(result, offset, unchecked((int)fields[i].TypeOid));
            PgBinary.WriteInt32(result, offset + 4, bytes?.Length ?? -1); offset += 8;
            if (bytes is not null) { Array.Copy(bytes, 0, result, offset, bytes.Length); offset += bytes.Length; }
        }
        return result;
    }

    static byte[] EncodeRange(PgTypeCatalog catalog, PgTypeDescription type, object value, int budget)
    {
        if (value is not KingbaseRange range) throw new InvalidCastException("A binary COPY range value requires KingbaseRange.");
        if (range.IsEmpty) return [0x01];
        var subtypeOid = type.Kind == 'm' ? MultirangeSubtypeOid(catalog, type) : type.RangeSubtypeOid;
        if (subtypeOid == 0) throw new NotSupportedException("The binary COPY range subtype is unavailable.");
        var flags = 0;
        if (range.LowerInclusive) flags |= 0x02;
        if (range.UpperInclusive) flags |= 0x04;
        if (range.Lower is null) flags |= 0x08;
        if (range.Upper is null) flags |= 0x10;
        byte[]? lower = null, upper = null;
        if (range.Lower is not null)
        {
            var item = range.LowerValue ?? DecodeText(catalog, subtypeOid, range.Lower);
            lower = Encode(catalog, subtypeOid, item, budget - 1 - 8);
        }
        if (range.Upper is not null)
        {
            var item = range.UpperValue ?? DecodeText(catalog, subtypeOid, range.Upper);
            upper = Encode(catalog, subtypeOid, item, budget - 1 - 8);
        }
        var total = 1 + (lower is null ? 0 : 4 + lower.Length) + (upper is null ? 0 : 4 + upper.Length);
        if (total > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        var result = new byte[total]; result[0] = (byte)flags; var offset = 1;
        if (lower is not null) { PgBinary.WriteInt32(result, offset, lower.Length); offset += 4; Array.Copy(lower, 0, result, offset, lower.Length); offset += lower.Length; }
        if (upper is not null) { PgBinary.WriteInt32(result, offset, upper.Length); offset += 4; Array.Copy(upper, 0, result, offset, upper.Length); }
        return result;
    }

    static object? DecodeText(PgTypeCatalog catalog, uint oid, string text) =>
        new PgTextCodecs(catalog).Decode(oid, text, "ISO, MDY", "postgres");

    internal static object Decode(PgTypeCatalog catalog, uint oid, byte[] bytes)
    {
        if (!catalog.ByOid.TryGetValue(oid, out var type)) throw Invalid();
        if (type.Kind == 'd') return Decode(catalog, type.BaseTypeOid, bytes);
        if (type.Kind is 'e' or 's')
        {
            var label = StrictText(bytes);
            try { _ = new PgTextCodecs(catalog).Encode(oid, label); }
            catch (Exception error) when (error is FormatException or ArgumentException or InvalidCastException or NotSupportedException) { throw Invalid(); }
            return label;
        }
        if (type.Kind == 'c') return DecodeComposite(catalog, type, bytes);
        if (type.Kind == 'r') return DecodeRange(catalog, type, bytes);
        if (type.Kind == 'm') return DecodeMultirange(catalog, type, bytes);
        if (type.Category == 'A') return DecodeArray(catalog, type, bytes);
        var codec = new PgTextCodecs(catalog).EffectiveCodec(type);
        if (!Scalar.Contains(codec)) throw new NotSupportedException("This type has no implemented binary COPY codec.");
        return PgBinaryCopyCodec.Decode(codec, bytes);
    }

    static Array DecodeArray(PgTypeCatalog catalog, PgTypeDescription type, byte[] bytes)
    {
        if (bytes.Length < 12) throw Invalid();
        var dimensions = PgBinary.ReadInt32(bytes, 0);
        var hasNull = PgBinary.ReadInt32(bytes, 4);
        var elementOid = unchecked((uint)PgBinary.ReadInt32(bytes, 8));
        if (dimensions < 0 || dimensions > 6 || hasNull is not (0 or 1) || elementOid != type.ElementTypeOid) throw Invalid();
        var elementClr = new PgTextCodecs(catalog).GetFieldType(elementOid);
        if (dimensions == 0)
        {
            if (bytes.Length != 12) throw Invalid();
            return Array.CreateInstance(elementClr, 0);
        }
        if (bytes.Length < 12 + 8 * dimensions) throw Invalid();
        var lengths = new int[dimensions];
        long total = 1;
        for (var i = 0; i < dimensions; i++)
        {
            var length = PgBinary.ReadInt32(bytes, 12 + 8 * i);
            if (length < 0) throw Invalid();
            lengths[i] = length;
            total *= length;
            if (total > MaxArrayElements) throw Invalid();
        }
        var values = Array.CreateInstance(elementClr, lengths);
        var offset = 12 + 8 * dimensions;
        for (var i = 0; i < total; i++)
        {
            if (offset + 4 > bytes.Length) throw Invalid();
            var length = PgBinary.ReadInt32(bytes, offset); offset += 4;
            if (length == -1)
            {
                if (hasNull == 0) throw Invalid();
                if (elementClr.IsValueType) throw new NotSupportedException("A NULL array element requires a reference element type.");
                continue;
            }
            if (length < 0 || length > bytes.Length - offset) throw Invalid();
            var item = Decode(catalog, elementOid, bytes.AsSpan(offset, length).ToArray());
            values.SetValue(item, Indices((int)i, lengths)); offset += length;
        }
        if (offset != bytes.Length) throw Invalid();
        return values;
    }

    static int[] Indices(int flat, int[] lengths)
    {
        var indices = new int[lengths.Length];
        for (var i = lengths.Length - 1; i >= 0; i--)
        {
            indices[i] = flat % lengths[i];
            flat /= lengths[i];
        }
        return indices;
    }

    static string[] DecodeComposite(PgTypeCatalog catalog, PgTypeDescription type, byte[] bytes)
    {
        if (bytes.Length < 4) throw Invalid();
        var count = PgBinary.ReadInt32(bytes, 0);
        if (count < 0 || count > 1024 || type.CompositeFields is { } expected && expected.Length != count) throw Invalid();
        var values = new string?[count];
        var offset = 4;
        for (var i = 0; i < count; i++)
        {
            if (offset + 8 > bytes.Length) throw Invalid();
            var fieldOid = unchecked((uint)PgBinary.ReadInt32(bytes, offset));
            var length = PgBinary.ReadInt32(bytes, offset + 4); offset += 8;
            if (length == -1) { values[i] = null; continue; }
            if (length < 0 || length > bytes.Length - offset) throw Invalid();
            var raw = bytes.AsSpan(offset, length).ToArray(); offset += length;
            if (fieldOid == UnknownOid) { values[i] = StrictText(raw); continue; }
            var item = Decode(catalog, fieldOid, raw);
            values[i] = new PgTextCodecs(catalog).Encode(fieldOid, item) ?? throw Invalid();
        }
        if (offset != bytes.Length) throw Invalid();
        return values!;
    }

    static KingbaseRange DecodeRange(PgTypeCatalog catalog, PgTypeDescription type, byte[] bytes)
    {
        if (bytes.Length < 1) throw Invalid();
        var flags = bytes[0];
        if ((flags & 0x01) != 0) { if (bytes.Length != 1) throw Invalid(); return KingbaseRange.Empty; }
        if ((flags & 0x80) != 0) throw new NotSupportedException("A multirange binary value is unsupported.");
        if ((flags & 0x20) != 0 || (flags & 0x40) != 0 || (flags & ~0x1F) != 0) throw Invalid();
        var subtypeOid = type.Kind == 'm' ? MultirangeSubtypeOid(catalog, type) : type.RangeSubtypeOid;
        if (subtypeOid == 0) throw new NotSupportedException("The binary COPY range subtype is unavailable.");
        var offset = 1;
        string? lower = null, upper = null;
        if ((flags & 0x08) == 0) lower = ReadRangeBound(catalog, subtypeOid, bytes, ref offset);
        if ((flags & 0x10) == 0) upper = ReadRangeBound(catalog, subtypeOid, bytes, ref offset);
        if (offset != bytes.Length) throw Invalid();
        try { return new KingbaseRange(lower, upper, (flags & 0x02) != 0, (flags & 0x04) != 0); }
        catch (ArgumentException) { throw Invalid(); }
    }

    static string ReadRangeBound(PgTypeCatalog catalog, uint subtypeOid, byte[] bytes, ref int offset)
    {
        if (offset + 4 > bytes.Length) throw Invalid();
        var length = PgBinary.ReadInt32(bytes, offset); offset += 4;
        if (length < 0 || length > bytes.Length - offset) throw Invalid();
        var item = Decode(catalog, subtypeOid, bytes.AsSpan(offset, length).ToArray()); offset += length;
        return new PgTextCodecs(catalog).Encode(subtypeOid, item) ?? throw Invalid();
    }

    static uint MultirangeSubtypeOid(PgTypeCatalog catalog, PgTypeDescription type)
    {
        if (type.RangeSubtypeOid != 0) return type.RangeSubtypeOid;
        const string suffix = "multirange";
        if (!type.Name.EndsWith(suffix, StringComparison.Ordinal)) return 0;
        var prefix = type.Name.Substring(0, type.Name.Length - suffix.Length);
        return catalog.ByName.TryGetValue(type.Namespace + "." + prefix, out var subtype) ? subtype.Oid : 0;
    }

    static byte[] EncodeMultirange(PgTypeCatalog catalog, PgTypeDescription type, object value, int budget)
    {
        var multirange = value switch
        {
            KingbaseMultirange rangeSet => rangeSet,
            string text => KingbaseMultirange.Parse(text),
            _ => throw new InvalidCastException("A binary COPY multirange value requires KingbaseMultirange or its text form.")
        };
        var payloads = new byte[multirange.Count][];
        long total = 4;
        for (var i = 0; i < payloads.Length; i++)
        {
            payloads[i] = EncodeRange(catalog, type, multirange.Ranges[i], budget - 4);
            total += 4 + payloads[i].Length;
            if (total > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        }
        var result = new byte[checked((int)total)]; PgBinary.WriteInt32(result, 0, payloads.Length);
        var offset = 4;
        foreach (var payload in payloads)
        {
            PgBinary.WriteInt32(result, offset, payload.Length); offset += 4;
            Array.Copy(payload, 0, result, offset, payload.Length); offset += payload.Length;
        }
        return result;
    }

    static KingbaseMultirange DecodeMultirange(PgTypeCatalog catalog, PgTypeDescription type, byte[] bytes)
    {
        if (bytes.Length < 4) throw Invalid();
        var count = PgBinary.ReadInt32(bytes, 0);
        if (count < 0 || count > MaxArrayElements) throw Invalid();
        var offset = 4; var ranges = new KingbaseRange[count];
        for (var i = 0; i < count; i++)
        {
            if (offset + 4 > bytes.Length) throw Invalid();
            var length = PgBinary.ReadInt32(bytes, offset); offset += 4;
            if (length < 0 || length > bytes.Length - offset) throw Invalid();
            ranges[i] = DecodeRange(catalog, type, bytes.AsSpan(offset, length).ToArray()); offset += length;
        }
        if (offset != bytes.Length) throw Invalid();
        return new KingbaseMultirange(ranges);
    }

    static string StrictText(byte[] bytes)
    {
        string text;
        try { text = PgBinary.Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw Invalid(); }
        return text.IndexOf('\0') >= 0 ? throw Invalid() : text;
    }

    static IOException Invalid() => new("Invalid binary COPY value.");
}
