using System.Text;

namespace KingbaseConnector;

/// <summary>
/// A PG range value: the empty range, or two boundary texts with their inclusivity. The boundary texts stay the
/// server's own scalar text, so the value carries no subtype identity; a range type is named by the result column.
/// </summary>
public readonly struct KingbaseRange : IEquatable<KingbaseRange>
{
    /// <summary>Creates a finite or half-unbounded range from its boundary texts.</summary>
    /// <param name="lower">Lower boundary text, or null for an unbounded side.</param>
    /// <param name="upper">Upper boundary text, or null for an unbounded side.</param>
    /// <param name="lowerInclusive">Whether the lower boundary itself belongs to the range.</param>
    /// <param name="upperInclusive">Whether the upper boundary itself belongs to the range.</param>
    /// <exception cref="ArgumentException">An unbounded side was marked inclusive.</exception>
    public KingbaseRange(string? lower, string? upper, bool lowerInclusive, bool upperInclusive)
        : this(false, lower, upper, lowerInclusive, upperInclusive)
    {
        if (lower is null && lowerInclusive) throw new ArgumentException("An unbounded lower side is exclusive.", nameof(lowerInclusive));
        if (upper is null && upperInclusive) throw new ArgumentException("An unbounded upper side is exclusive.", nameof(upperInclusive));
        if (lower is not null && !IsBoundText(lower)) throw new ArgumentException("A lower boundary carries a NUL character.", nameof(lower));
        if (upper is not null && !IsBoundText(upper)) throw new ArgumentException("An upper boundary carries a NUL character.", nameof(upper));
    }

    KingbaseRange(bool empty, string? lower, string? upper, bool lowerInclusive, bool upperInclusive,
        object? lowerValue = null, object? upperValue = null)
    {
        IsEmpty = empty; Lower = lower; Upper = upper; LowerInclusive = lowerInclusive; UpperInclusive = upperInclusive;
        LowerValue = lowerValue; UpperValue = upperValue;
    }

    /// <summary>The empty range, which contains no value and has no boundaries.</summary>
    public static KingbaseRange Empty { get; } = new(true, null, null, false, false);

    /// <summary>Whether this is the empty range.</summary>
    public bool IsEmpty { get; }
    /// <summary>Lower boundary text, or null when the lower side is unbounded.</summary>
    public string? Lower { get; }
    /// <summary>Upper boundary text, or null when the upper side is unbounded.</summary>
    public string? Upper { get; }
    /// <summary>The lower boundary decoded through the catalog range subtype, or null when unbounded/empty/unknown.</summary>
    public object? LowerValue { get; }
    /// <summary>The upper boundary decoded through the catalog range subtype, or null when unbounded/empty/unknown.</summary>
    public object? UpperValue { get; }
    /// <summary>Whether the lower boundary itself belongs to the range.</summary>
    public bool LowerInclusive { get; }
    /// <summary>Whether the upper boundary itself belongs to the range.</summary>
    public bool UpperInclusive { get; }
    /// <summary>Whether the range has no lower boundary.</summary>
    public bool IsLowerInfinite => !IsEmpty && Lower is null;
    /// <summary>Whether the range has no upper boundary.</summary>
    public bool IsUpperInfinite => !IsEmpty && Upper is null;

    /// <summary>Parses the PG range text form, including quoted boundaries and their doubled escapes.</summary>
    /// <exception cref="FormatException">The text is not a canonical or parseable PG range.</exception>
    public static KingbaseRange Parse(string text)
    {
        if (text is null) throw new ArgumentNullException(nameof(text));
        if (!TryParse(text, out var value)) throw new FormatException("Invalid PG range text.");
        return value;
    }

    /// <summary>Parses the PG range text form without throwing.</summary>
    public static bool TryParse(string? text, out KingbaseRange value)
    {
        value = Empty;
        if (text is null) return false;
        if (text == "empty") return true;
        if (text.Length < 3 || text[0] is not ('[' or '(') || text[text.Length - 1] is not (')' or ']')) return false;
        var index = 1;
        if (!ReadBound(text, ref index, out var lower)) return false;
        if (index >= text.Length || text[index] != ',') return false;
        index++;
        if (!ReadBound(text, ref index, out var upper)) return false;
        if (index != text.Length - 1) return false;
        // An omitted side is infinite, and an infinite side is always exclusive.
        if ((lower is null && text[0] != '(') || (upper is null && text[text.Length - 1] != ')')) return false;
        value = new KingbaseRange(lower, upper, text[0] == '[', text[text.Length - 1] == ']');
        return true;
    }

    static bool ReadBound(string text, ref int index, out string? bound)
    {
        bound = null;
        if (index < text.Length && text[index] == '"')
        {
            var quoted = new StringBuilder();
            index++;
            while (index < text.Length)
            {
                if (text[index] == '"')
                {
                    if (index + 1 < text.Length && text[index + 1] == '"') { quoted.Append('"'); index += 2; continue; }
                    index++;
                    bound = quoted.ToString();
                    return true;
                }
                if (text[index] == '\\')
                {
                    if (index + 1 >= text.Length || text[index + 1] != '\\') return false;
                    quoted.Append('\\');
                    index += 2;
                    continue;
                }
                quoted.Append(text[index++]);
            }
            return false;
        }
        var start = index;
        while (index < text.Length && text[index] is not (',' or ')' or ']'))
        {
            // The canonical form quotes a boundary carrying a structural character, a quote, a backslash or whitespace.
            if (text[index] is '"' or '\\' or '(' or '[' or ' ' or '\t' or '\n' or '\r' or '\f' or '\v') return false;
            index++;
        }
        if (index > start) bound = text.Substring(start, index - start);
        return true;
    }

    /// <summary>Returns the PG text form, quoting each boundary that needs quoting.</summary>
    public override string ToString()
    {
        if (IsEmpty) return "empty";
        var text = new StringBuilder();
        text.Append(LowerInclusive ? '[' : '(');
        AppendBound(text, Lower);
        text.Append(',');
        AppendBound(text, Upper);
        text.Append(UpperInclusive ? ']' : ')');
        return text.ToString();
    }

    static void AppendBound(StringBuilder text, string? bound)
    {
        if (bound is null) return;
        if (!NeedsQuotes(bound)) { text.Append(bound); return; }
        text.Append('"');
        foreach (var c in bound)
        {
            if (c is '"' or '\\') text.Append(c);
            text.Append(c);
        }
        text.Append('"');
    }

    static bool NeedsQuotes(string bound) => bound.Length == 0 || bound.Any(c =>
        c is '(' or ')' or '[' or ']' or ',' or '"' or '\\' or ' ' or '\t' or '\n' or '\r' or '\f' or '\v');

    static bool IsBoundText(string bound) => bound.IndexOf('\0') < 0;

    internal KingbaseRange WithTypedBounds(object? lowerValue, object? upperValue) =>
        new(IsEmpty, Lower, Upper, LowerInclusive, UpperInclusive, lowerValue, upperValue);

    /// <summary>Compares the empty flag, both boundary texts and both inclusivity flags.</summary>
    public bool Equals(KingbaseRange other) => IsEmpty == other.IsEmpty && Lower == other.Lower && Upper == other.Upper &&
        LowerInclusive == other.LowerInclusive && UpperInclusive == other.UpperInclusive;
    public override bool Equals(object? obj) => obj is KingbaseRange other && Equals(other);
    public override int GetHashCode() => unchecked((((IsEmpty ? 1 : 0) * 397 ^ (Lower?.GetHashCode() ?? 0)) * 397 ^
        (Upper?.GetHashCode() ?? 0)) * 397 ^ (LowerInclusive ? 1 : 0) * 31 ^ (UpperInclusive ? 1 : 0));
    public static bool operator ==(KingbaseRange left, KingbaseRange right) => left.Equals(right);
    public static bool operator !=(KingbaseRange left, KingbaseRange right) => !left.Equals(right);
}
