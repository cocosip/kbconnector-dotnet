using System.Security.Cryptography;
using System.Text;

namespace KingbaseConnector.Protocol;

/// <summary>Native MySQL protocol primitives for the handshake and mysql_native_password/caching_sha2_password scrambles.</summary>
internal static class PgMySqlHandshake
{
    internal const uint LongPassword = 0x00000001;
    internal const uint ConnectWithDb = 0x00000008;
    internal const uint Protocol41 = 0x00000200;
    internal const uint Transactions = 0x00002000;
    internal const uint SecureConnection = 0x00008000;
    internal const uint PluginAuth = 0x00080000;
    internal const uint ClientSsl = 0x00000800;
    internal const string NativePassword = "mysql_native_password";
    internal const string CachingSha2Password = "caching_sha2_password";
    internal const byte ProtocolVersion = 10;
    const int MaxGreetingLength = 4096;

    internal sealed class Greeting
    {
        internal Greeting(string serverVersion, uint connectionId, byte[] seed, uint capabilities,
            byte characterSet, ushort status, string authPlugin)
        {
            ServerVersion = serverVersion; ConnectionId = connectionId; Seed = seed;
            Capabilities = capabilities; CharacterSet = characterSet; Status = status; AuthPlugin = authPlugin;
        }
        internal string ServerVersion { get; }
        internal uint ConnectionId { get; }
        internal byte[] Seed { get; }
        internal uint Capabilities { get; }
        internal byte CharacterSet { get; }
        internal ushort Status { get; }
        internal string AuthPlugin { get; }
    }

    internal static Greeting ParseGreeting(byte[] payload)
    {
        if (payload is null) throw new ArgumentNullException(nameof(payload));
        if (payload.Length < 1 || payload.Length > MaxGreetingLength || payload[0] != ProtocolVersion)
            throw new IOException("Invalid MySQL greeting packet.");
        var offset = 1;
        var versionEnd = Array.IndexOf(payload, (byte)0, offset);
        if (versionEnd < 0 || versionEnd == offset) throw new IOException("Invalid MySQL server version.");
        var version = Encoding.ASCII.GetString(payload, offset, versionEnd - offset);
        offset = versionEnd + 1;
        if (payload.Length - offset < 4 + 8 + 1 + 2) throw new IOException("Truncated MySQL greeting packet.");
        var connectionId = ReadUInt32(payload, offset); offset += 4;
        var seed = new byte[20];
        Buffer.BlockCopy(payload, offset, seed, 0, 8); offset += 8;
        if (payload[offset++] != 0) throw new IOException("Invalid MySQL greeting filler.");
        var capabilities = (uint)ReadUInt16(payload, offset); offset += 2;
        if (payload.Length - offset < 1 + 2 + 2 + 1 + 10) throw new IOException("Truncated MySQL greeting packet.");
        var characterSet = payload[offset++];
        var status = ReadUInt16(payload, offset); offset += 2;
        capabilities |= (uint)ReadUInt16(payload, offset) << 16; offset += 2;
        var authLength = payload[offset++];
        offset += 10;
        var plugin = "";
        if ((capabilities & PluginAuth) != 0)
        {
            var secondLength = Math.Min(13, payload.Length - offset);
            var second = new byte[secondLength];
            Buffer.BlockCopy(payload, offset, second, 0, secondLength); offset += secondLength;
            var used = 0;
            while (used < second.Length && second[used] != 0) used++;
            var total = Math.Min(12, used);
            Buffer.BlockCopy(second, 0, seed, 8, total);
            if (offset < payload.Length)
            {
                var pluginEnd = Array.IndexOf(payload, (byte)0, offset);
                if (pluginEnd < 0) throw new IOException("Invalid MySQL auth plugin name.");
                plugin = Encoding.ASCII.GetString(payload, offset, pluginEnd - offset);
                offset = pluginEnd + 1;
                if (offset != payload.Length) throw new IOException("Trailing MySQL greeting bytes.");
            }
        }
        else if (offset != payload.Length) throw new IOException("Trailing MySQL greeting bytes.");
        return new Greeting(version, connectionId, seed, capabilities, characterSet, status, plugin);
    }

    internal static byte[] Scramble(string plugin, string password, byte[] seed)
    {
        if (seed is null) throw new ArgumentNullException(nameof(seed));
        if (plugin is not (NativePassword or CachingSha2Password))
            throw new NotSupportedException("Unsupported MySQL authentication plugin.");
        if (password.Length == 0) return Array.Empty<byte>();
        if (seed.Length == 0) throw new ArgumentException("A MySQL auth seed is required.", nameof(seed));
        using var algorithm = plugin == NativePassword ? SHA1.Create() : (HashAlgorithm)SHA256.Create();
        var first = algorithm.ComputeHash(Encoding.UTF8.GetBytes(password));
        var doubleFirst = algorithm.ComputeHash(first);
        var third = algorithm.ComputeHash(plugin == NativePassword ? Concat(seed, doubleFirst) : Concat(doubleFirst, seed));
        var scramble = new byte[first.Length];
        for (var i = 0; i < first.Length; i++) scramble[i] = (byte)(first[i] ^ third[i]);
        return scramble;
    }

    internal static byte[] BuildHandshakeResponse(Greeting greeting, string username, string? database, string password, string? plugin = null, bool ssl = false)
    {
        if (greeting is null) throw new ArgumentNullException(nameof(greeting));
        if (username is null) throw new ArgumentNullException(nameof(username));
        if ((greeting.Capabilities & Protocol41) == 0) throw new NotSupportedException("MySQL server requires protocol 4.1 support.");
        if (username.IndexOf('\0') >= 0 || (database is not null && database.IndexOf('\0') >= 0))
            throw new ArgumentException("MySQL names cannot contain NUL.");
        if (ssl && (greeting.Capabilities & ClientSsl) == 0) throw new NotSupportedException("MySQL server does not support TLS.");
        var capabilities = greeting.Capabilities & (LongPassword | ConnectWithDb | Protocol41 | Transactions | SecureConnection | PluginAuth | ClientSsl);
        if (ssl) capabilities |= ClientSsl; else capabilities &= ~ClientSsl;
        if (database is not null && (capabilities & ConnectWithDb) == 0)
            throw new NotSupportedException("MySQL server does not support database selection.");
        var authPlugin = plugin ?? (greeting.AuthPlugin == "" ? NativePassword : greeting.AuthPlugin);
        var auth = Scramble(authPlugin, password, greeting.Seed);
        if ((capabilities & SecureConnection) == 0 && auth.Length != 0) throw new NotSupportedException("MySQL server cannot carry a secure password response.");
        using var output = new MemoryStream();
        WriteUInt32(output, capabilities); WriteUInt32(output, 16 * 1024 * 1024); output.WriteByte(33);
        output.Write(new byte[23], 0, 23);
        WriteNullTerminated(output, username);
        if ((capabilities & SecureConnection) != 0)
        {
            if (auth.Length > 255) throw new InvalidOperationException("MySQL auth response is too long.");
            output.WriteByte((byte)auth.Length); output.Write(auth, 0, auth.Length);
        }
        else output.WriteByte(0);
        if ((capabilities & ConnectWithDb) != 0) WriteNullTerminated(output, database ?? "");
        if ((capabilities & PluginAuth) != 0) WriteNullTerminated(output, authPlugin);
        return output.ToArray();
    }

    internal static byte[] BuildSslRequest(Greeting greeting)
    {
        if (greeting is null) throw new ArgumentNullException(nameof(greeting));
        if ((greeting.Capabilities & ClientSsl) == 0) throw new NotSupportedException("MySQL server does not support TLS.");
        var capabilities = (greeting.Capabilities & (LongPassword | ConnectWithDb | Protocol41 | Transactions | SecureConnection | PluginAuth | ClientSsl)) | ClientSsl;
        var request = new byte[32];
        request[0] = (byte)capabilities; request[1] = (byte)(capabilities >> 8);
        request[2] = (byte)(capabilities >> 16); request[3] = (byte)(capabilities >> 24);
        request[4] = 0; request[5] = 0; request[6] = 0; request[7] = 1; // 16 MiB max packet
        request[8] = 33;
        return request;
    }

    static byte[] Concat(byte[] left, byte[] right)
    {
        var result = new byte[left.Length + right.Length];
        Buffer.BlockCopy(left, 0, result, 0, left.Length);
        Buffer.BlockCopy(right, 0, result, left.Length, right.Length);
        return result;
    }

    static void WriteNullTerminated(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        stream.Write(bytes, 0, bytes.Length); stream.WriteByte(0);
    }
    static void WriteUInt32(Stream stream, uint value)
    {
        stream.WriteByte((byte)value); stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)(value >> 16)); stream.WriteByte((byte)(value >> 24));
    }
    static ushort ReadUInt16(byte[] bytes, int offset) => (ushort)(bytes[offset] | (bytes[offset + 1] << 8));
    static uint ReadUInt32(byte[] bytes, int offset) => (uint)(bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16) | (bytes[offset + 3] << 24));
}
