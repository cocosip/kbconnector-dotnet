using System.Globalization;
using System.Text;

namespace KingbaseConnector.Protocol;

/// <summary>Encodes COM_STMT_EXECUTE parameters and decodes the MySQL binary result-row value representation.</summary>
internal static class PgMySqlBinary
{
    const byte Tiny = 0x01, Short = 0x02, Long = 0x03, Float = 0x04, Double = 0x05, Null = 0x06,
        Time = 0x0B, DateTime = 0x0C, NewDecimal = 0xF6, Blob = 0xFC, VarString = 0xFD;

    internal static byte[] BuildExecute(uint statementId, IReadOnlyList<KingbaseParameter> parameters)
    {
        if (parameters is null) throw new ArgumentNullException(nameof(parameters));
        var payload = new List<byte>(32 + parameters.Count * 8);
        payload.Add(0x17);
        AddUInt32(payload, statementId);
        payload.Add(0); // CURSOR_TYPE_NO_CURSOR
        AddUInt32(payload, 1);
        if (parameters.Count == 0) return payload.ToArray();
        var bitmap = new byte[(parameters.Count + 7) / 8];
        var types = new (byte Code, bool Unsigned)[parameters.Count];
        for (var i = 0; i < parameters.Count; i++)
        {
            var value = parameters[i].Value;
            if (value is null or DBNull) { bitmap[i >> 3] |= (byte)(1 << (i & 7)); types[i] = (Null, false); continue; }
            types[i] = Classify(value);
        }
        payload.AddRange(bitmap);
        payload.Add(1); // new-params-bound-flag: type definitions follow
        foreach (var (code, unsigned) in types)
        {
            AddUInt16(payload, code);
            payload.Add(unsigned ? (byte)0x80 : (byte)0);
        }
        for (var i = 0; i < parameters.Count; i++)
        {
            var value = parameters[i].Value;
            if (value is null or DBNull) continue;
            AppendValue(payload, types[i].Code, value);
        }
        return payload.ToArray();
    }

    internal static byte[]?[] DecodeRow(IReadOnlyList<PgMySqlColumn> columns, byte[] packet)
    {
        if (columns is null) throw new ArgumentNullException(nameof(columns));
        if (packet is null) throw new ArgumentNullException(nameof(packet));
        if (packet.Length == 0 || packet[0] != 0x00) throw new IOException("Invalid MySQL binary row header.");
        var bitmapLength = (columns.Count + 7 + 2) / 8;
        if (packet.Length < 1 + bitmapLength) throw new IOException("Truncated MySQL binary row null bitmap.");
        var offset = 1 + bitmapLength;
        var row = new byte[]?[columns.Count];
        for (var i = 0; i < row.Length; i++)
        {
            if ((packet[1 + ((i + 2) >> 3)] & (1 << ((i + 2) & 7))) != 0) continue;
            row[i] = DecodeValue(columns[i], packet, ref offset);
        }
        if (offset != packet.Length) throw new IOException("Trailing MySQL binary row bytes.");
        return row;
    }

    static (byte Code, bool Unsigned) Classify(object value) => value switch
    {
        sbyte => (Tiny, false),
        byte => (Tiny, true),
        short => (Short, false),
        ushort => (Short, true),
        int => (Long, false),
        uint => (Long, true),
        long => (0x08, false),
        ulong => (0x08, true),
        bool => (Tiny, false),
        float => (Float, false),
        double => (Double, false),
        decimal => (NewDecimal, false),
        System.DateTime => (DateTime, false),
        TimeSpan => (Time, false),
        byte[] => (Blob, false),
        string or char or Guid => (VarString, false),
        _ => (VarString, false)
    };

    static void AppendValue(List<byte> payload, byte code, object value)
    {
        switch (code)
        {
            case Tiny:
                payload.Add(value switch { bool b => b ? (byte)1 : (byte)0, sbyte s => unchecked((byte)s), _ => Convert.ToByte(value, CultureInfo.InvariantCulture) });
                break;
            case Short:
                AddUInt16(payload, value is short signed ? unchecked((ushort)signed) : Convert.ToUInt16(value, CultureInfo.InvariantCulture));
                break;
            case Long:
                AddUInt32(payload, value is int i ? unchecked((uint)i) : Convert.ToUInt32(value, CultureInfo.InvariantCulture));
                break;
            case 0x08:
                AddUInt64(payload, value is long l ? unchecked((ulong)l) : Convert.ToUInt64(value, CultureInfo.InvariantCulture));
                break;
            case Float:
                payload.AddRange(BitConverter.GetBytes(Convert.ToSingle(value, CultureInfo.InvariantCulture)));
                break;
            case Double:
                payload.AddRange(BitConverter.GetBytes(Convert.ToDouble(value, CultureInfo.InvariantCulture)));
                break;
            case NewDecimal:
                AddLengthEncoded(payload, Encoding.ASCII.GetBytes(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0"));
                break;
            case DateTime:
                AppendDateTime(payload, (DateTime)value);
                break;
            case Time:
                AppendTime(payload, (TimeSpan)value);
                break;
            case Blob:
                AddLengthEncoded(payload, (byte[])value);
                break;
            case VarString:
                var text = value switch
                {
                    string s => s,
                    char c => c.ToString(),
                    Guid g => g.ToString("D"),
                    IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? "",
                    _ => value.ToString() ?? ""
                };
                AddLengthEncoded(payload, Encoding.UTF8.GetBytes(text));
                break;
        }
    }

    static void AppendDateTime(List<byte> payload, DateTime value)
    {
        var micro = (uint)((value.Ticks % TimeSpan.TicksPerSecond) / 10);
        payload.Add(micro == 0 ? (byte)7 : (byte)11);
        AddUInt16(payload, (ushort)value.Year);
        payload.Add((byte)value.Month); payload.Add((byte)value.Day);
        payload.Add((byte)value.Hour); payload.Add((byte)value.Minute); payload.Add((byte)value.Second);
        if (micro != 0) AddUInt32(payload, micro);
    }

    static void AppendTime(List<byte> payload, TimeSpan value)
    {
        if (value == TimeSpan.MinValue) throw new ArgumentOutOfRangeException(nameof(value), "MySQL TIME cannot encode TimeSpan.MinValue.");
        var ticks = value.Ticks;
        var negative = ticks < 0;
        if (negative) ticks = -ticks;
        var micro = (uint)((ticks % TimeSpan.TicksPerSecond) / 10);
        ticks /= TimeSpan.TicksPerSecond;
        var days = (uint)(ticks / 86400);
        var hours = (byte)((ticks % 86400) / 3600);
        var minutes = (byte)((ticks % 3600) / 60);
        var seconds = (byte)(ticks % 60);
        payload.Add(micro == 0 ? (byte)8 : (byte)12);
        payload.Add(negative ? (byte)1 : (byte)0);
        AddUInt32(payload, days);
        payload.Add(hours); payload.Add(minutes); payload.Add(seconds);
        if (micro != 0) AddUInt32(payload, micro);
    }

    static void AddLengthEncoded(List<byte> payload, byte[] bytes)
    {
        var length = bytes.Length;
        if (length < 0xFB) payload.Add((byte)length);
        else if (length <= ushort.MaxValue) { payload.Add(0xFC); payload.Add((byte)length); payload.Add((byte)(length >> 8)); }
        else if (length <= 0xFFFFFF) { payload.Add(0xFD); payload.Add((byte)length); payload.Add((byte)(length >> 8)); payload.Add((byte)(length >> 16)); }
        else
        {
            payload.Add(0xFE);
            for (var i = 0; i < 8; i++) payload.Add((byte)((ulong)length >> (i * 8)));
        }
        if (length != 0) payload.AddRange(bytes);
    }

    static void AddUInt16(List<byte> payload, ushort value)
    { payload.Add((byte)value); payload.Add((byte)(value >> 8)); }

    static void AddUInt32(List<byte> payload, uint value)
    { payload.Add((byte)value); payload.Add((byte)(value >> 8)); payload.Add((byte)(value >> 16)); payload.Add((byte)(value >> 24)); }

    static void AddUInt64(List<byte> payload, ulong value)
    {
        for (var i = 0; i < 8; i++) payload.Add((byte)(value >> (i * 8)));
    }

    static byte[] DecodeValue(PgMySqlColumn column, byte[] packet, ref int offset)
    {
        switch (column.TypeCode)
        {
            case 0x01:
                return Ascii(column, IsUnsigned(column) ? ReadByte(packet, ref offset).ToString(CultureInfo.InvariantCulture)
                    : unchecked((sbyte)ReadByte(packet, ref offset)).ToString(CultureInfo.InvariantCulture));
            case 0x02:
                return Ascii(column, IsUnsigned(column) ? ReadUInt16(packet, ref offset).ToString(CultureInfo.InvariantCulture)
                    : unchecked((short)ReadUInt16(packet, ref offset)).ToString(CultureInfo.InvariantCulture));
            case 0x0D:
                return Ascii(column, ReadUInt16(packet, ref offset).ToString(CultureInfo.InvariantCulture));
            case 0x03:
            case 0x09:
                return Ascii(column, IsUnsigned(column) ? ReadUInt32(packet, ref offset).ToString(CultureInfo.InvariantCulture)
                    : unchecked((int)ReadUInt32(packet, ref offset)).ToString(CultureInfo.InvariantCulture));
            case 0x08:
                return Ascii(column, IsUnsigned(column) ? ReadUInt64(packet, ref offset).ToString(CultureInfo.InvariantCulture)
                    : unchecked((long)ReadUInt64(packet, ref offset)).ToString(CultureInfo.InvariantCulture));
            case 0x04:
                Require(packet, offset, 4);
                var single = BitConverter.ToSingle(packet, offset); offset += 4;
                return Ascii(column, single.ToString("R", CultureInfo.InvariantCulture));
            case 0x05:
                Require(packet, offset, 8);
                var number = BitConverter.ToDouble(packet, offset); offset += 8;
                return Ascii(column, number.ToString("R", CultureInfo.InvariantCulture));
            case 0x00:
            case 0xF6:
                return ReadLengthEncoded(packet, ref offset) ?? Array.Empty<byte>();
            case 0x06:
                return null!;
            case 0x07:
            case 0x0A:
            case 0x0C:
            case 0x11:
            case 0x12:
                return Encoding.ASCII.GetBytes(ReadDateTime(column.TypeCode, packet, ref offset));
            case 0x0B:
            case 0x13:
                return Encoding.ASCII.GetBytes(ReadTime(packet, ref offset));
            case 0x0F:
            case 0x10:
            case 0xF5:
            case 0xF7:
            case 0xF8:
            case 0xF9:
            case 0xFA:
            case 0xFB:
            case 0xFC:
            case 0xFD:
            case 0xFE:
            case 0xFF:
                return ReadLengthEncoded(packet, ref offset) ?? Array.Empty<byte>();
            default:
                throw new IOException("Unsupported MySQL binary column type " + column.TypeCode.ToString(CultureInfo.InvariantCulture) + ".");
        }
    }

    static string ReadDateTime(byte type, byte[] packet, ref int offset)
    {
        var length = ReadByte(packet, ref offset);
        if (length is not (0 or 4 or 7 or 11)) throw new IOException("Invalid MySQL binary DATETIME length.");
        var dateOnly = type is 0x0A or 0x11;
        if (dateOnly && length is not (0 or 4)) throw new IOException("Invalid MySQL binary DATE length.");
        if (length == 0) return dateOnly ? "0000-00-00" : "0000-00-00 00:00:00";
        Require(packet, offset, length);
        var year = packet[offset] | (packet[offset + 1] << 8);
        var month = packet[offset + 2]; var day = packet[offset + 3]; offset += 4;
        var text = year.ToString("0000", CultureInfo.InvariantCulture) + "-" + month.ToString("00") + "-" + day.ToString("00");
        if (dateOnly) return text;
        var hour = 0; var minute = 0; var second = 0; uint micro = 0;
        if (length >= 7)
        {
            hour = packet[offset]; minute = packet[offset + 1]; second = packet[offset + 2]; offset += 3;
            if (length == 11) { micro = ReadUInt32(packet, ref offset); }
        }
        text += " " + hour.ToString("00") + ":" + minute.ToString("00") + ":" + second.ToString("00");
        if (length == 11) text += "." + micro.ToString("000000", CultureInfo.InvariantCulture);
        return text;
    }

    static string ReadTime(byte[] packet, ref int offset)
    {
        var length = ReadByte(packet, ref offset);
        if (length is not (0 or 8 or 12)) throw new IOException("Invalid MySQL binary TIME length.");
        if (length == 0) return "00:00:00";
        Require(packet, offset, length);
        var negative = ReadByte(packet, ref offset) != 0;
        var days = ReadUInt32(packet, ref offset);
        var hours = packet[offset]; var minutes = packet[offset + 1]; var seconds = packet[offset + 2]; offset += 3;
        uint micro = 0;
        if (length == 12) micro = ReadUInt32(packet, ref offset);
        var totalHours = (ulong)days * 24 + hours;
        var text = (negative ? "-" : "") + totalHours.ToString("00", CultureInfo.InvariantCulture) + ":" +
            minutes.ToString("00") + ":" + seconds.ToString("00");
        if (length == 12) text += "." + micro.ToString("000000", CultureInfo.InvariantCulture);
        return text;
    }

    static bool IsUnsigned(PgMySqlColumn column) => (column.Flags & PgMySqlTypeMap.UnsignedFlag) != 0;
    static byte[] Ascii(PgMySqlColumn column, string text) => Encoding.ASCII.GetBytes(text);

    internal static string DecodeNumericText(PgMySqlColumn column, byte[] raw)
    {
        var offset = 0;
        switch (column.TypeCode)
        {
            case 0x01: return (IsUnsigned(column) ? ReadByte(raw, ref offset).ToString(CultureInfo.InvariantCulture)
                : unchecked((sbyte)ReadByte(raw, ref offset)).ToString(CultureInfo.InvariantCulture));
            case 0x02: return (IsUnsigned(column) ? ReadUInt16(raw, ref offset).ToString(CultureInfo.InvariantCulture)
                : unchecked((short)ReadUInt16(raw, ref offset)).ToString(CultureInfo.InvariantCulture));
            case 0x0D: return ReadUInt16(raw, ref offset).ToString(CultureInfo.InvariantCulture);
            case 0x03:
            case 0x09: return (IsUnsigned(column) ? ReadUInt32(raw, ref offset).ToString(CultureInfo.InvariantCulture)
                : unchecked((int)ReadUInt32(raw, ref offset)).ToString(CultureInfo.InvariantCulture));
            case 0x08: return (IsUnsigned(column) ? ReadUInt64(raw, ref offset).ToString(CultureInfo.InvariantCulture)
                : unchecked((long)ReadUInt64(raw, ref offset)).ToString(CultureInfo.InvariantCulture));
            case 0x04:
                Require(raw, 0, 4);
                return BitConverter.ToSingle(raw, 0).ToString("R", CultureInfo.InvariantCulture);
            case 0x05:
                Require(raw, 0, 8);
                return BitConverter.ToDouble(raw, 0).ToString("R", CultureInfo.InvariantCulture);
            default: throw new IOException("Unsupported fixed-width MySQL binary column type.");
        }
    }

    internal static string DecodeTemporalText(byte type, byte[] encoded)
    {
        var offset = 0;
        var text = type is 0x0B or 0x13 ? ReadTime(encoded, ref offset) : ReadDateTime(type, encoded, ref offset);
        if (offset != encoded.Length) throw new IOException("Trailing MySQL binary temporal bytes.");
        return text;
    }

    static byte ReadByte(byte[] packet, ref int offset)
    { Require(packet, offset, 1); return packet[offset++]; }

    static ushort ReadUInt16(byte[] packet, ref int offset)
    { Require(packet, offset, 2); var value = (ushort)(packet[offset] | (packet[offset + 1] << 8)); offset += 2; return value; }

    static uint ReadUInt32(byte[] packet, ref int offset)
    {
        Require(packet, offset, 4);
        var value = (uint)(packet[offset] | (packet[offset + 1] << 8) | (packet[offset + 2] << 16) | (packet[offset + 3] << 24));
        offset += 4; return value;
    }

    static ulong ReadUInt64(byte[] packet, ref int offset)
    {
        Require(packet, offset, 8);
        ulong value = 0;
        for (var i = 0; i < 8; i++) value |= (ulong)packet[offset + i] << (i * 8);
        offset += 8; return value;
    }

    static byte[]? ReadLengthEncoded(byte[] packet, ref int offset)
    {
        if (offset >= packet.Length) throw new IOException("Truncated MySQL length-encoded value.");
        var first = packet[offset++];
        if (first == 0xFB) return null;
        int length;
        if (first < 0xFB) length = first;
        else if (first == 0xFC)
        {
            Require(packet, offset, 2);
            length = packet[offset] | (packet[offset + 1] << 8); offset += 2;
        }
        else if (first == 0xFD)
        {
            Require(packet, offset, 3);
            length = packet[offset] | (packet[offset + 1] << 8) | (packet[offset + 2] << 16); offset += 3;
        }
        else if (first == 0xFE)
        {
            var wide = ReadUInt64(packet, ref offset);
            if (wide > int.MaxValue) throw new IOException("MySQL binary value exceeds the supported size.");
            length = (int)wide;
        }
        else throw new IOException("Invalid MySQL length-encoded value.");
        Require(packet, offset, length);
        var value = new byte[length];
        if (length != 0) Buffer.BlockCopy(packet, offset, value, 0, length);
        offset += length;
        return value;
    }

    static void Require(byte[] packet, int offset, int count)
    {
        if (offset < 0 || count < 0 || offset > packet.Length - count) throw new IOException("Truncated MySQL binary value.");
    }
}
