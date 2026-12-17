using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace KingbaseConnector.Protocol;

internal static class PgBinaryCopyNetwork
{
    internal static bool Supports(string name) => name is "inet" or "cidr" or "macaddr" or "macaddr8";

    internal static byte[] Encode(string name, object value, int budget)
    {
        if (name is "macaddr" or "macaddr8")
        {
            if (value is not KingbaseMacAddress mac)
                throw new InvalidCastException("Binary COPY MAC input requires a KingbaseMacAddress.");
            if (mac.IsEightByte != (name == "macaddr8"))
                throw new InvalidCastException("Binary COPY MAC input width does not match its selector.");
            if (mac.Bytes.Length > budget)
                throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
            return (byte[])mac.Bytes.Clone();
        }
        if (value is not KingbaseInet inet)
            throw new InvalidCastException("Binary COPY inet/cidr input requires a KingbaseInet.");
        var address = inet.Address;
        var bytes = address.GetAddressBytes();
        if (bytes.Length is not (4 or 16))
            throw new InvalidCastException("Binary COPY inet/cidr input requires an IPv4 or IPv6 address.");
        var maximum = bytes.Length == 4 ? 32 : 128;
        var slash = inet.Text.IndexOf('/');
        var bits = slash < 0 ? maximum :
            int.Parse(inet.Text.Substring(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture);
        var length = 4 + bytes.Length;
        if (length > budget) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
        var result = new byte[length];
        result[0] = (byte)(bytes.Length == 4 ? 2 : 3);
        result[1] = (byte)bits;
        result[2] = (byte)(name == "cidr" ? 1 : 0);
        result[3] = (byte)bytes.Length;
        Buffer.BlockCopy(bytes, 0, result, 4, bytes.Length);
        return result;
    }

    internal static object Decode(string name, byte[] bytes)
    {
        if (name is "macaddr" or "macaddr8")
        {
            if (bytes.Length != (name == "macaddr" ? 6 : 8)) throw Invalid();
            var macText = new StringBuilder(bytes.Length * 3 - 1);
            for (var index = 0; index < bytes.Length; index++)
            {
                if (index != 0) macText.Append(':');
                macText.Append(bytes[index].ToString("x2", CultureInfo.InvariantCulture));
            }
            return new KingbaseMacAddress(macText.ToString());
        }
        if (bytes.Length < 4 || bytes.Length != 4 + bytes[3]) throw Invalid();
        var family = bytes[0];
        var bits = bytes[1];
        if (family is not (2 or 3) || bytes[2] is not (0 or 1) ||
            (family == 2 && bytes[3] != 4) || (family == 3 && bytes[3] != 16)) throw Invalid();
        var maximum = family == 2 ? 32 : 128;
        if (bits > maximum) throw Invalid();
        var addressBytes = new byte[bytes[3]];
        Buffer.BlockCopy(bytes, 4, addressBytes, 0, addressBytes.Length);
        var text = new IPAddress(addressBytes).ToString();
        if (name == "cidr" || bits != maximum)
            text += "/" + bits.ToString(CultureInfo.InvariantCulture);
        return new KingbaseInet(text);
    }

    static IOException Invalid() => new("Invalid binary COPY value.");
}
