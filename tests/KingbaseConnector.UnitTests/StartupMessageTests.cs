using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.UnitTests;

public sealed class StartupMessageTests
{
    [Fact]
    public void ApplicationNameIsClippedToSixtyThreeBytesOnCharacterBoundaries()
    {
        Assert.Equal(new string('a', 63), Clip(new string('a', 100)));
        Assert.Equal(new string('数', 21), Clip(new string('数', 30)));
        Assert.Equal(new string('数', 21), Clip(new string('数', 21) + "a"));
        Assert.Equal(string.Concat(Enumerable.Repeat("😀", 15)), Clip(string.Concat(Enumerable.Repeat("😀", 20))));
        Assert.Equal("", Clip(""));
        Assert.Equal("short", Clip("short"));
    }

    [Fact]
    public void StartupEmbedsTheClippedNameAndOmitsEmptySettings()
    {
        var message = Encoding.UTF8.GetString(PgFrontendMessages.Startup("user", "db", new string('数', 30), "", ""));
        Assert.Contains("application_name\0" + new string('数', 21) + "\0", message);
        Assert.DoesNotContain(new string('数', 22), message);
        Assert.DoesNotContain("search_path", message);
        Assert.DoesNotContain("TimeZone", message);
    }

    static string Clip(string value) => PgFrontendMessages.ClipBytes(value, PgFrontendMessages.ApplicationNameLimit);
}
