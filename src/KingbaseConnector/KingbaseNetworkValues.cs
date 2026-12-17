using System.Globalization;
using System.Net;

namespace KingbaseConnector;

/// <summary>A client-side inet or cidr parameter value; the server still validates the address and prefix.</summary>
public readonly struct KingbaseInet : IEquatable<KingbaseInet>
{
    /// <summary>Creates a value from the server's address[/prefix] text form.</summary>
    public KingbaseInet(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("An inet text value is required.", nameof(text));
        var slash = text.IndexOf('/');
        var addressText = slash < 0 ? text : text.Substring(0, slash);
        if (!IPAddress.TryParse(addressText, out var address)) throw new FormatException("Invalid inet address.");
        if (slash >= 0)
        {
            if (slash == text.Length - 1 || text.IndexOf('/', slash + 1) >= 0 ||
                !int.TryParse(text.Substring(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var prefix))
                throw new FormatException("Invalid inet prefix length.");
            var maximum = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
            if (prefix < 0 || prefix > maximum) throw new FormatException("Invalid inet prefix length.");
            Text = addressText + "/" + prefix.ToString(CultureInfo.InvariantCulture);
        }
        else Text = addressText;
        Address = address;
    }

    /// <summary>Creates a value from a parsed address and optional prefix; -1 leaves the prefix absent.</summary>
    public KingbaseInet(IPAddress address, int prefixLength = -1)
    {
        if (address is null) throw new ArgumentNullException(nameof(address));
        var maximum = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
        if (prefixLength < -1 || prefixLength > maximum) throw new ArgumentOutOfRangeException(nameof(prefixLength));
        Address = address;
        Text = address + (prefixLength < 0 ? "" : "/" + prefixLength.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>The address text with its prefix, when present.</summary>
    public string Text { get; }
    /// <summary>The parsed IP address.</summary>
    public IPAddress Address { get; }
    public override string ToString() => Text;
    public bool Equals(KingbaseInet other) => string.Equals(Text, other.Text, StringComparison.Ordinal);
    public override bool Equals(object? obj) => obj is KingbaseInet other && Equals(other);
    public override int GetHashCode() => Text?.GetHashCode() ?? 0;
    public static bool operator ==(KingbaseInet left, KingbaseInet right) => left.Equals(right);
    public static bool operator !=(KingbaseInet left, KingbaseInet right) => !left.Equals(right);
}

/// <summary>A client-side macaddr/macaddr8 parameter value with six or eight colon-separated bytes.</summary>
public readonly struct KingbaseMacAddress : IEquatable<KingbaseMacAddress>
{
    /// <summary>Creates a value from a colon-separated hexadecimal address.</summary>
    public KingbaseMacAddress(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("A MAC address is required.", nameof(text));
        if (!TryParse(text, out var bytes)) throw new FormatException("A MAC address requires six or eight bytes.");
        Bytes = bytes;
        Text = string.Join(":", bytes.Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
    }

    /// <summary>The canonical lowercase colon-separated text.</summary>
    public string Text { get; }
    /// <summary>The parsed bytes (six or eight).</summary>
    public byte[] Bytes { get; }
    public bool IsEightByte => Bytes.Length == 8;
    public override string ToString() => Text;
    public bool Equals(KingbaseMacAddress other) => string.Equals(Text, other.Text, StringComparison.Ordinal);
    public override bool Equals(object? obj) => obj is KingbaseMacAddress other && Equals(other);
    public override int GetHashCode() => Text?.GetHashCode() ?? 0;
    public static bool operator ==(KingbaseMacAddress left, KingbaseMacAddress right) => left.Equals(right);
    public static bool operator !=(KingbaseMacAddress left, KingbaseMacAddress right) => !left.Equals(right);

    // PostgreSQL accepts colon, hyphen or dot grouped forms as well as an unseparated hexadecimal string.
    static bool TryParse(string text, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        string hex;
        var separator = text.IndexOfAny(new[] { ':', '-', '.' });
        if (separator >= 0)
        {
            var sep = text[separator];
            var parts = text.Split(sep);
            if (parts.Length < 2 || parts.Any(part => part.Length == 0)) return false;
            if (sep == '.')
            {
                if (parts.Any(part => part.Length != 4)) return false;
                hex = string.Concat(parts);
            }
            else
            {
                var length = parts[0].Length;
                if (length is not (2 or 4 or 6 or 8) || parts.Any(part => part.Length != length)) return false;
                hex = string.Concat(parts);
                if (hex.Length is not (12 or 16)) return false;
            }
        }
        else hex = text;
        if (hex.Length is not (12 or 16) || hex.Any(character => !Uri.IsHexDigit(character))) return false;
        bytes = new byte[hex.Length / 2];
        for (var index = 0; index < bytes.Length; index++)
            if (!byte.TryParse(hex.Substring(index * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out bytes[index])) return false;
        return true;
    }
}
