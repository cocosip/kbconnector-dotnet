using System.Globalization;

namespace KingbaseConnector;

/// <summary>An Oracle-compatible YEAR TO MONTH interval preserving the total signed months.</summary>
public readonly struct KingbaseIntervalYm : IEquatable<KingbaseIntervalYm>
{
    /// <summary>The largest signed month count supported by the native 32-bit layout.</summary>
    public const long MaxMonths = int.MaxValue;
    public const long MinMonths = int.MinValue;

    public KingbaseIntervalYm(long months)
    {
        if (months < MinMonths || months > MaxMonths)
            throw new ArgumentOutOfRangeException(nameof(months), "The year-to-month interval is outside the supported range.");
        Months = months;
    }

    public long Months { get; }

    public static KingbaseIntervalYm Parse(string text)
    {
        if (text is null) throw new ArgumentNullException(nameof(text));
        if (!TryParse(text, out var value)) throw new FormatException("Invalid year-to-month interval text.");
        return value;
    }

    public static bool TryParse(string? text, out KingbaseIntervalYm value)
    {
        value = default;
        if (text is null || text.Length is < 3 or > 13) return false;
        var negative = false;
        var index = 0;
        if (text[0] is '+' or '-') { negative = text[0] == '-'; index = 1; }
        var separator = text.IndexOf('-', index);
        if (separator < 0 || separator - index is < 1 or > 9 || text.Length - separator - 1 is < 1 or > 2) return false;
        for (var i = index; i < separator; i++) if (text[i] is < '0' or > '9') return false;
        for (var i = separator + 1; i < text.Length; i++) if (text[i] is < '0' or > '9') return false;
        if (!long.TryParse(text.Substring(index, separator - index), NumberStyles.None, CultureInfo.InvariantCulture, out var years) ||
            !int.TryParse(text.Substring(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var months) ||
            years > 999_999_999 || months is < 0 or > 11) return false;
        var total = years * 12 + months;
        var signed = negative ? -total : total;
        if (signed < MinMonths || signed > MaxMonths) return false;
        value = new KingbaseIntervalYm(signed);
        return true;
    }

    public override string ToString()
    {
        var absolute = Math.Abs(Months);
        return (Months < 0 ? "-" : "+") + (absolute / 12).ToString("D9", CultureInfo.InvariantCulture) + "-" +
            (absolute % 12).ToString("D2", CultureInfo.InvariantCulture);
    }

    public bool Equals(KingbaseIntervalYm other) => Months == other.Months;
    public override bool Equals(object? obj) => obj is KingbaseIntervalYm other && Equals(other);
    public override int GetHashCode() => Months.GetHashCode();
    public static bool operator ==(KingbaseIntervalYm left, KingbaseIntervalYm right) => left.Equals(right);
    public static bool operator !=(KingbaseIntervalYm left, KingbaseIntervalYm right) => !left.Equals(right);
}
