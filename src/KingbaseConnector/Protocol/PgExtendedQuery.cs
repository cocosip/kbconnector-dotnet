namespace KingbaseConnector.Protocol;

internal sealed class PgQueryParameter(uint typeOid, object? value, bool binary = false)
{
    internal uint TypeOid { get; } = typeOid;
    internal object? Value { get; } = value;
    internal bool Binary { get; } = binary;
}

internal static class PgExtendedQuery
{
    const int MaxBytes = 1024 * 1024;
    internal static byte[][] Encode(string sql, PgTypeCatalog catalog, IReadOnlyList<PgQueryParameter> parameters,
        IReadOnlyList<short>? resultFormats = null) =>
        EncodeCore(sql, catalog, parameters, "", includeParse: true, resultFormats: resultFormats);

    internal static byte[][] EncodePrepared(string name, PgTypeCatalog catalog, IReadOnlyList<PgQueryParameter> parameters,
        IReadOnlyList<short>? resultFormats = null) =>
        EncodeCore("", catalog, parameters, name, includeParse: false, resultFormats: resultFormats);

    internal static byte[][] EncodePrepare(string sql, IReadOnlyList<uint> oids, string name)
    {
        var length = 7L + PgFrontendMessages.CStringLength(name) + PgFrontendMessages.CStringLength(sql) + 4L * oids.Count;
        if (oids.Count > 1024 || length + 5 > MaxBytes) throw TooLarge();
        return [Parse(sql, oids, name, (int)length), PgFrontendMessages.Sync()];
    }

    internal static byte[][] EncodeDescribe(string sql, IReadOnlyList<uint> oids)
    {
        var frames = EncodePrepare(sql, oids, "");
        if (frames[0].Length + 12 > MaxBytes)
        {
            Array.Clear(frames[0], 0, frames[0].Length);
            throw TooLarge();
        }
        return [frames[0], [(byte)'D', 0, 0, 0, 6, (byte)'S', 0], frames[1]];
    }

    internal static byte[][] EncodeClose(string name)
    {
        var message = new byte[6 + PgFrontendMessages.CStringLength(name)];
        message[0] = (byte)'C';
        PgBinary.WriteInt32(message, 1, message.Length - 1);
        message[5] = (byte)'S';
        PgBinary.Utf8.GetBytes(name, 0, name.Length, message, 6);
        return [message, PgFrontendMessages.Sync()];
    }

    static byte[][] EncodeCore(string sql, PgTypeCatalog catalog, IReadOnlyList<PgQueryParameter> parameters,
        string name, bool includeParse, IReadOnlyList<short>? resultFormats = null)
    {
        var codecs = new PgTextCodecs(catalog);
        if (parameters is null) throw new ArgumentNullException(nameof(parameters));
        if (parameters.Count > 1024) throw TooLarge();
        var snapshot = parameters.ToArray();
        if (snapshot.Length > 1024) throw TooLarge();
        if (resultFormats is not null && (resultFormats.Count > 1024 || resultFormats.Any(format => format is not (0 or 1))))
            throw TooLarge();
        var resultBytes = resultFormats is null ? 0 : 2L * resultFormats.Count;
        var sqlLength = PgFrontendMessages.CStringLength(sql);
        var nameBytes = PgFrontendMessages.CStringLength(name) - 1;
        var parseLength = includeParse ? 8L + nameBytes + sqlLength + 4L * snapshot.Length : 0;
        var bindLength = 13L + nameBytes + 4L * snapshot.Length + resultBytes;
        if (parseLength + bindLength + 22 > MaxBytes) throw TooLarge();
        var values = new string?[snapshot.Length];
        var binaryValues = new byte[]?[snapshot.Length];
        var lengths = new int[snapshot.Length];
        var hasBinary = snapshot.Any(parameter => parameter is { Binary: true });
        var formatBytes = hasBinary ? 2L * snapshot.Length : 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            var parameter = snapshot[i] ?? throw new ArgumentException("PG query parameters cannot contain null entries.", nameof(parameters));
            if (parameter.Binary)
            {
                if (parameter.Value is null or DBNull) { lengths[i] = -1; continue; }
                byte[] bytes;
                if (parameter.Value is byte[] raw) bytes = raw;
                else if (parameter.Value is System.Collections.BitArray bits) bytes = PgMySqlBit.Encode(bits);
                else throw new InvalidOperationException("A binary PG parameter requires a Byte[] value.");
                binaryValues[i] = bytes; lengths[i] = bytes.Length;
                bindLength += bytes.Length;
                if (parseLength + bindLength + formatBytes + 22 > MaxBytes) throw TooLarge();
                continue;
            }
            values[i] = codecs.Encode(parameter.TypeOid, parameter.Value);
            lengths[i] = values[i] is null ? -1 : PgBinary.Utf8.GetByteCount(values[i]!);
            bindLength += Math.Max(0, lengths[i]);
            if (parseLength + bindLength + formatBytes + 22 > MaxBytes) throw TooLarge();
        }

        bindLength += formatBytes;
        var bind = new byte[(int)bindLength];
        byte[][] messages = [bind, [(byte)'D', 0, 0, 0, 6, (byte)'P', 0],
            [(byte)'E', 0, 0, 0, 9, 0, 0, 0, 0, 0], PgFrontendMessages.Sync()];
        if (includeParse) messages = [Parse(sql, snapshot.Select(p => p.TypeOid).ToArray(), name, (int)parseLength), .. messages];
        bind[0] = (byte)'B';
        PgBinary.WriteInt32(bind, 1, bind.Length - 1);
        PgBinary.Utf8.GetBytes(name, 0, name.Length, bind, 6);
        WriteCount(bind, 7 + nameBytes, hasBinary ? snapshot.Length : 0);
        var formatOffset = 9 + nameBytes;
        if (hasBinary)
        {
            for (var i = 0; i < snapshot.Length; i++) WriteCount(bind, formatOffset + 2 * i, snapshot[i].Binary ? 1 : 0);
        }
        var countOffset = 9 + nameBytes + (int)formatBytes;
        WriteCount(bind, countOffset, snapshot.Length);
        var offset = countOffset + 2;
        for (var i = 0; i < snapshot.Length; i++)
        {
            PgBinary.WriteInt32(bind, offset, lengths[i]);
            offset += 4;
            if (binaryValues[i] is { } bytes) { bytes.CopyTo(bind, offset); offset += bytes.Length; continue; }
            if (values[i] is not { } text) continue;
            offset += PgBinary.Utf8.GetBytes(text, 0, text.Length, bind, offset);
        }
        WriteCount(bind, offset, resultFormats?.Count ?? 0);
        if (resultFormats is not null)
            for (var i = 0; i < resultFormats.Count; i++) WriteCount(bind, offset + 2 + 2 * i, resultFormats[i]);
        return messages;
    }

    static byte[] Parse(string sql, IReadOnlyList<uint> oids, string name, int length)
    {
        var message = new byte[length];
        message[0] = (byte)'P';
        PgBinary.WriteInt32(message, 1, message.Length - 1);
        var offset = 5;
        offset += PgBinary.Utf8.GetBytes(name, 0, name.Length, message, offset) + 1;
        offset += PgBinary.Utf8.GetBytes(sql, 0, sql.Length, message, offset) + 1;
        WriteCount(message, offset, oids.Count);
        offset += 2;
        foreach (var oid in oids)
        {
            PgBinary.WriteInt32(message, offset, unchecked((int)oid));
            offset += 4;
        }
        return message;
    }

    static void WriteCount(byte[] message, int offset, int count)
    {
        message[offset] = (byte)(count >> 8);
        message[offset + 1] = (byte)count;
    }
    static ArgumentException TooLarge() => new("PG extended query exceeds the parameter or encoded-byte limit.");
}
