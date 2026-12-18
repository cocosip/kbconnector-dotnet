namespace KingbaseConnector;

/// <summary>A PostgreSQL multirange value: an ordered set of ranges in server text form.</summary>
public sealed class KingbaseMultirange : IEquatable<KingbaseMultirange>
{
    readonly KingbaseRange[] _ranges;
    public KingbaseMultirange(IEnumerable<KingbaseRange> ranges)
    {
        if (ranges is null) throw new ArgumentNullException(nameof(ranges));
        _ranges = ranges.ToArray();
    }
    public IReadOnlyList<KingbaseRange> Ranges => _ranges;
    public int Count => _ranges.Length;
    public bool IsEmpty => _ranges.Length == 0;
    public static KingbaseMultirange Empty { get; } = new(Array.Empty<KingbaseRange>());
    public static KingbaseMultirange Parse(string text)
    {
        if (!TryParse(text, out var value)) throw new FormatException("Invalid PG multirange text.");
        return value;
    }
    public static bool TryParse(string? text, out KingbaseMultirange value)
    {
        value = Empty;
        if (text is null) return false;
        var trimmed = text.Trim();
        if (trimmed == "{}") return true;
        if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[trimmed.Length - 1] != '}') return false;
        var ranges = new List<KingbaseRange>();
        var start = 1; var depth = 0; var quoted = false;
        for (var i = 1; i < trimmed.Length - 1; i++)
        {
            var c = trimmed[i];
            if (c == '"')
            {
                if (quoted && i + 1 < trimmed.Length - 1 && trimmed[i + 1] == '"') { i++; continue; }
                quoted = !quoted; continue;
            }
            if (quoted) continue;
            if (c is '[' or '(') depth++;
            else if (c is ']' or ')') depth--;
            else if (c == ',' && depth == 0)
            {
                if (!KingbaseRange.TryParse(trimmed.Substring(start, i - start), out var range)) return false;
                ranges.Add(range); start = i + 1;
            }
            if (depth < 0) return false;
        }
        if (quoted || depth != 0 || start >= trimmed.Length - 1) return false;
        if (!KingbaseRange.TryParse(trimmed.Substring(start, trimmed.Length - 1 - start), out var last)) return false;
        ranges.Add(last); value = new KingbaseMultirange(ranges); return true;
    }
    public override string ToString() => "{" + string.Join(",", _ranges.Select(range => range.ToString())) + "}";
    public bool Equals(KingbaseMultirange? other)
    {
        if (other is null || _ranges.Length != other._ranges.Length) return false;
        for (var i = 0; i < _ranges.Length; i++) if (!_ranges[i].Equals(other._ranges[i])) return false;
        return true;
    }
    public override bool Equals(object? obj) => obj is KingbaseMultirange other && Equals(other);
    public override int GetHashCode()
    {
        var hash = 17;
        foreach (var range in _ranges) hash = hash * 31 + range.GetHashCode();
        return hash;
    }
}
