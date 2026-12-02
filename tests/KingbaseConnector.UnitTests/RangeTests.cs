namespace KingbaseConnector.UnitTests;

public sealed class RangeTests
{
    [Theory]
    [InlineData("[1,10)", "1", "10", true, false)]
    [InlineData("[1,10]", "1", "10", true, true)]
    [InlineData("(1,10)", "1", "10", false, false)]
    [InlineData("(,6)", null, "6", false, false)]
    [InlineData("[1,)", "1", null, true, false)]
    [InlineData("(,)", null, null, false, false)]
    [InlineData("(,5]", null, "5", false, true)]
    public void BoundsAndInclusivityArePreserved(string text, string? lower, string? upper, bool lowerInclusive, bool upperInclusive)
    {
        var value = KingbaseRange.Parse(text);
        Assert.False(value.IsEmpty);
        Assert.Equal(lower, value.Lower);
        Assert.Equal(upper, value.Upper);
        Assert.Equal(lowerInclusive, value.LowerInclusive);
        Assert.Equal(upperInclusive, value.UpperInclusive);
        Assert.Equal(text, value.ToString());
        Assert.True(KingbaseRange.TryParse(text, out var parsed));
        Assert.Equal(value, parsed);
        Assert.Equal(value.GetHashCode(), parsed.GetHashCode());
        Assert.True(value == parsed);
        Assert.False(value != parsed);
        Assert.Equal(value, (object)parsed);
    }

    [Theory]
    [InlineData("[\"a,b\",\"c\"\"d\")", "a,b", "c\"d")]
    [InlineData("[\"a\\\\b\",c)", "a\\b", "c")]
    [InlineData("[\"\",\"\")", "", "")]
    [InlineData("[abc,def)", "abc", "def")]
    public void QuotedBoundsAreUnescapedAndReemitted(string text, string lower, string upper)
    {
        var value = KingbaseRange.Parse(text);
        Assert.Equal(lower, value.Lower);
        Assert.Equal(upper, value.Upper);
        Assert.Equal(text, value.ToString());
    }

    [Fact]
    public void EmptyIsDistinctFromUnbounded()
    {
        var empty = KingbaseRange.Parse("empty");
        Assert.True(empty.IsEmpty);
        Assert.Null(empty.Lower);
        Assert.Null(empty.Upper);
        Assert.Equal("empty", empty.ToString());
        Assert.Equal(KingbaseRange.Empty, empty);
        var unbounded = KingbaseRange.Parse("(,)");
        Assert.False(unbounded.IsEmpty);
        Assert.True(unbounded.IsLowerInfinite);
        Assert.True(unbounded.IsUpperInfinite);
        Assert.NotEqual(empty, unbounded);
        Assert.True(KingbaseRange.Parse("[1,)").IsUpperInfinite);
        Assert.False(KingbaseRange.Parse("[1,10)").IsLowerInfinite);
        Assert.True(KingbaseRange.Empty.IsEmpty);
        Assert.False(default(KingbaseRange).IsEmpty);
        Assert.Equal("(,)", default(KingbaseRange).ToString());
    }

    [Fact]
    public void ConstructorRejectsInclusiveInfiniteSidesAndNulBounds()
    {
        var value = new KingbaseRange("1", "10", lowerInclusive: true, upperInclusive: false);
        Assert.Equal("[1,10)", value.ToString());
        Assert.Throws<ArgumentException>(() => new KingbaseRange(null, "10", lowerInclusive: true, upperInclusive: false));
        Assert.Throws<ArgumentException>(() => new KingbaseRange("1", null, lowerInclusive: false, upperInclusive: true));
        Assert.Throws<ArgumentException>(() => new KingbaseRange("a\0b", "10", lowerInclusive: true, upperInclusive: false));
        Assert.Throws<ArgumentException>(() => new KingbaseRange("1", "a\0b", lowerInclusive: true, upperInclusive: false));
    }

    [Theory]
    [InlineData("[1,10")]
    [InlineData("1,10)")]
    [InlineData("[1,10)junk")]
    [InlineData("[1 2,3)")]
    [InlineData("[]")]
    [InlineData("(,)x")]
    [InlineData("[1,,2)")]
    [InlineData("[\"a\"b,c)")]
    [InlineData("[,5)")]
    [InlineData("[1,]")]
    [InlineData("")]
    [InlineData("empty ")]
    [InlineData("(1,2")]
    [InlineData("[\"a\\n\",c)")]
    public void MalformedTextIsRejected(string text)
    {
        Assert.Throws<FormatException>(() => KingbaseRange.Parse(text));
        Assert.False(KingbaseRange.TryParse(text, out _));
        Assert.False(KingbaseRange.TryParse(null, out _));
    }
}
