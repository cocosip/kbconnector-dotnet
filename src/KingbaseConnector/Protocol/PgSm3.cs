namespace KingbaseConnector.Protocol;

/// <summary>SM3 hash and HMAC-SM3 primitives used by SCRAM-SM3 authentication.</summary>
internal static class PgSm3
{
    static readonly uint[] Initial =
    [
        0x7380166f, 0x4914b2b9, 0x172442d7, 0xda8a0600,
        0xa96f30bc, 0x163138aa, 0xe38dee4d, 0xb0fb0e4e
    ];

    internal static byte[] Hash(byte[] data)
    {
        var length = data.Length;
        var bitLength = (ulong)length * 8;
        var padded = new byte[(length + 9 + 63) / 64 * 64];
        Buffer.BlockCopy(data, 0, padded, 0, length);
        padded[length] = 0x80;
        var lengthOffset = padded.Length - 8;
        for (var i = 0; i < 8; i++) padded[lengthOffset + i] = (byte)(bitLength >> (56 - i * 8));
        var v = (uint[])Initial.Clone();
        var w = new uint[68];
        var wp = new uint[64];
        for (var offset = 0; offset < padded.Length; offset += 64)
        {
            for (var i = 0; i < 16; i++) w[i] = ReadUInt32(padded, offset + i * 4);
            for (var j = 16; j < 68; j++)
                w[j] = P1(w[j - 16] ^ w[j - 9] ^ Rotate(w[j - 3], 15)) ^ Rotate(w[j - 13], 7) ^ w[j - 6];
            for (var j = 0; j < 64; j++) wp[j] = w[j] ^ w[j + 4];
            uint a = v[0], b = v[1], c = v[2], d = v[3], e = v[4], f = v[5], g = v[6], h = v[7];
            for (var j = 0; j < 64; j++)
            {
                var tj = j < 16 ? 0x79cc4519u : 0x7a879d8au;
                var ss1 = Rotate(Rotate(a, 12) + e + Rotate(tj, j % 32), 7);
                var ss2 = ss1 ^ Rotate(a, 12);
                var tt1 = (j < 16 ? a ^ b ^ c : (a & b) | (a & c) | (b & c)) + d + ss2 + wp[j];
                var tt2 = (j < 16 ? e ^ f ^ g : (e & f) | (~e & g)) + h + ss1 + w[j];
                d = c; c = Rotate(b, 9); b = a; a = tt1;
                h = g; g = Rotate(f, 19); f = e; e = P0(tt2);
            }
            v[0] ^= a; v[1] ^= b; v[2] ^= c; v[3] ^= d; v[4] ^= e; v[5] ^= f; v[6] ^= g; v[7] ^= h;
        }
        var result = new byte[32];
        for (var i = 0; i < 8; i++)
        {
            var value = v[i];
            result[i * 4] = (byte)(value >> 24);
            result[i * 4 + 1] = (byte)(value >> 16);
            result[i * 4 + 2] = (byte)(value >> 8);
            result[i * 4 + 3] = (byte)value;
        }
        return result;
    }

    internal static byte[] Hmac(byte[] key, byte[] data)
    {
        if (key.Length > 64) key = Hash(key);
        var inner = new byte[64 + data.Length];
        var outer = new byte[64 + 32];
        for (var i = 0; i < 64; i++)
        {
            var k = i < key.Length ? key[i] : (byte)0;
            inner[i] = (byte)(k ^ 0x36);
            outer[i] = (byte)(k ^ 0x5c);
        }
        Buffer.BlockCopy(data, 0, inner, 64, data.Length);
        var innerHash = Hash(inner);
        Buffer.BlockCopy(innerHash, 0, outer, 64, 32);
        return Hash(outer);
    }

    internal static byte[] Derive(byte[] password, byte[] salt, int iterations, CancellationToken token = default)
    {
        var initial = new byte[salt.Length + 4];
        Buffer.BlockCopy(salt, 0, initial, 0, salt.Length);
        initial[initial.Length - 1] = 1;
        var u = Hmac(password, initial);
        var result = (byte[])u.Clone();
        for (var i = 1; i < iterations; i++)
        {
            if ((i & 63) == 0) token.ThrowIfCancellationRequested();
            u = Hmac(password, u);
            for (var j = 0; j < result.Length; j++) result[j] ^= u[j];
        }
        token.ThrowIfCancellationRequested();
        return result;
    }

    static uint Rotate(uint value, int bits) => bits == 0 ? value : (value << bits) | (value >> (32 - bits));
    static uint P0(uint value) => value ^ Rotate(value, 9) ^ Rotate(value, 17);
    static uint P1(uint value) => value ^ Rotate(value, 15) ^ Rotate(value, 23);
    static uint ReadUInt32(byte[] bytes, int offset) =>
        ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16) | ((uint)bytes[offset + 2] << 8) | bytes[offset + 3];
}
