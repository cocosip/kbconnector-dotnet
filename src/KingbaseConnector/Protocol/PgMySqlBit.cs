using System.Collections;

namespace KingbaseConnector.Protocol;

// KingbaseES MySQL compatibility type sys.bit uses PG-wire typsend/typrecv.
// Binary form: 8-byte big-endian significant bit count + MSB-first packed bits (at least one payload byte).
// Text form (mysql_bit_out) is "0x" plus minimal big-endian bytes; readers decode significant bits and use typmod.
internal static class PgMySqlBit
{
    const int MaxBits = PgBinaryCopyCodec.MaxRowBytes * 8;

    internal static byte[] Encode(BitArray bits, int budget = PgBinaryCopyCodec.MaxRowBytes)
    {
        PgTextCodecs.ValidateBitLength(bits);
        var payload = Math.Max(1, (bits.Length + 7) / 8);
        var length = 8 + payload;
        if (length > budget) throw new ArgumentException("Binary MySQL BIT value exceeds the field budget.");
        var bytes = new byte[length];
        WriteInt64(bytes, 0, bits.Length);
        for (var i = 0; i < bits.Length; i++) if (bits[i]) bytes[8 + i / 8] |= (byte)(0x80 >> (i % 8));
        return bytes;
    }

    internal static BitArray Decode(byte[] bytes)
    {
        if (bytes.Length < 9) throw Invalid();
        var length = ReadInt64(bytes, 0);
        if (length < 0 || length > MaxBits) throw Invalid();
        var count = (int)length;
        var payloadBits = (bytes.Length - 8) * 8;
        if (count > payloadBits) throw Invalid();
        for (var i = count; i < payloadBits; i++)
            if ((bytes[8 + i / 8] & (0x80 >> (i % 8))) != 0) throw Invalid();
        var bits = new BitArray(count);
        for (var i = 0; i < count; i++) bits[i] = (bytes[8 + i / 8] & (0x80 >> (i % 8))) != 0;
        return bits;
    }

    internal static BitArray FromBigEndianBytes(byte[] raw)
    {
        var first = 0;
        while (first < raw.Length && raw[first] == 0) first++;
        if (first == raw.Length) return new BitArray(0);
        var lead = 0;
        while (((raw[first] << lead) & 0x80) == 0) lead++;
        var bits = new BitArray((raw.Length - first) * 8 - lead);
        var offset = 0;
        for (var size = 7 - lead; size >= 0; size--) bits[offset++] = (raw[first] & (1 << size)) != 0;
        for (var index = first + 1; index < raw.Length; index++)
            for (var size = 7; size >= 0; size--) bits[offset++] = (raw[index] & (1 << size)) != 0;
        return bits;
    }

    internal static string EncodeText(BitArray bits)
    {
        PgTextCodecs.ValidateBitLength(bits);
        var count = Math.Max(1, (bits.Length + 7) / 8);
        var raw = new byte[count];
        for (var i = 0; i < bits.Length; i++)
            if (bits[i])
            {
                var position = bits.Length - 1 - i;
                raw[count - 1 - position / 8] |= (byte)(1 << (position % 8));
            }
        const string digits = "0123456789abcdef";
        var text = new char[2 + count * 2];
        text[0] = '0'; text[1] = 'x';
        for (var i = 0; i < count; i++) { text[2 + i * 2] = digits[raw[i] >> 4]; text[3 + i * 2] = digits[raw[i] & 15]; }
        return new string(text);
    }

    static void WriteInt64(byte[] bytes, int offset, long value)
    {
        for (var i = 7; i >= 0; i--) { bytes[offset + i] = (byte)value; value >>= 8; }
    }

    static long ReadInt64(byte[] bytes, int offset)
    {
        long value = 0;
        for (var i = 0; i < 8; i++) value = (value << 8) | bytes[offset + i];
        return value;
    }

    static IOException Invalid() => new("Invalid binary MySQL BIT value.");
}
