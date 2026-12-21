using System.Globalization;

namespace KingbaseConnector;

/// <summary>An Oracle-compatible DAY TO SECOND interval with signed calendar days and exact nanoseconds.</summary>
public readonly struct KingbaseIntervalDs : IEquatable<KingbaseIntervalDs>
{
    public const int MaxDays = 999_999_999;
    public const long MaxNanosecondsPerDay = 86_400_000_000_000L;

    public KingbaseIntervalDs(int days, long nanoseconds)
    {
        if (days is < -MaxDays or > MaxDays)
            throw new ArgumentOutOfRangeException(nameof(days), "The day value is outside the supported range.");
        if (nanoseconds <= -MaxNanosecondsPerDay || nanoseconds >= MaxNanosecondsPerDay)
            throw new ArgumentOutOfRangeException(nameof(nanoseconds), "The time component must be below 24 hours in magnitude.");
        if (days > 0 && nanoseconds < 0 || days < 0 && nanoseconds > 0)
            throw new ArgumentException("The day and time components of a day-to-second interval must share a sign.");
        Days = days;
        Nanoseconds = nanoseconds;
    }

    public int Days { get; }
    public long Nanoseconds { get; }

    public static KingbaseIntervalDs Parse(string text)
    {
        if (text is null) throw new ArgumentNullException(nameof(text));
        if (!TryParse(text, out var value)) throw new FormatException("Invalid day-to-second interval text.");
        return value;
    }

    public static bool TryParse(string? text, out KingbaseIntervalDs value)
    {
        value = default;
        if (text is null || text.Length < 10) return false;
        var negative = false;
        var index = 0;
        if (text[0] is '+' or '-') { negative = text[0] == '-'; index = 1; }
        var space = text.IndexOf(' ', index);
        if (space < 0 || space - index is < 1 or > 9) return false;
        for (var i = index; i < space; i++) if (text[i] is < '0' or > '9') return false;
        if (!int.TryParse(text.Substring(index, space - index), NumberStyles.None, CultureInfo.InvariantCulture, out var days) || days > MaxDays) return false;
        var clock = space + 1;
        if (text.Length - clock is < 8 or > 18 || text[clock + 2] != ':' || text[clock + 5] != ':') return false;
        var hours = TwoDigits(text, clock);
        var minutes = TwoDigits(text, clock + 3);
        var seconds = TwoDigits(text, clock + 6);
        if (hours is < 0 or > 23 || minutes is < 0 or > 59 || seconds is < 0 or > 59) return false;
        var nanos = (hours * 3600L + minutes * 60 + seconds) * 1_000_000_000L;
        var end = clock + 8;
        if (end < text.Length)
        {
            if (text[end] != '.' || text.Length - end - 1 is < 1 or > 9) return false;
            var fraction = 0L;
            for (var i = end + 1; i < text.Length; i++)
            {
                if (text[i] is < '0' or > '9') return false;
                fraction = fraction * 10 + (text[i] - '0');
            }
            for (var i = text.Length - end - 1; i < 9; i++) fraction *= 10;
            nanos += fraction;
        }
        value = new KingbaseIntervalDs(negative ? -days : days, negative ? -nanos : nanos);
        return true;
    }

    static int TwoDigits(string text, int offset)
    {
        var high = text[offset];
        var low = text[offset + 1];
        if (high is < '0' or > '9' || low is < '0' or > '9') return -1;
        return (high - '0') * 10 + low - '0';
    }

    public override string ToString()
    {
        var negative = Days < 0 || Days == 0 && Nanoseconds < 0;
        var days = Math.Abs((long)Days);
        var nanos = Math.Abs(Nanoseconds);
        var seconds = nanos / 1_000_000_000L;
        var fraction = nanos % 1_000_000_000L;
        var hours = seconds / 3600;
        var minutes = seconds / 60 % 60;
        seconds %= 60;
        return (negative ? "-" : "+") + days.ToString("D9", CultureInfo.InvariantCulture) + " " +
            hours.ToString("D2", CultureInfo.InvariantCulture) + ":" + minutes.ToString("D2", CultureInfo.InvariantCulture) + ":" +
            seconds.ToString("D2", CultureInfo.InvariantCulture) + "." + fraction.ToString("D9", CultureInfo.InvariantCulture);
    }

    public bool Equals(KingbaseIntervalDs other) => Days == other.Days && Nanoseconds == other.Nanoseconds;
    public override bool Equals(object? obj) => obj is KingbaseIntervalDs other && Equals(other);
    public override int GetHashCode() => unchecked(Days * 397 ^ Nanoseconds.GetHashCode());
    public static bool operator ==(KingbaseIntervalDs left, KingbaseIntervalDs right) => left.Equals(right);
    public static bool operator !=(KingbaseIntervalDs left, KingbaseIntervalDs right) => !left.Equals(right);
}
