using KingbaseConnector;

namespace KingbaseConnector.UnitTests;

public sealed class PassfileTests
{
    [Fact]
    public void WildcardsFirstMatchCommentsAndMalformedLinesFollowTheLibpqRules()
    {
        var lines = new[]
        {
            "# ignored comment",
            "",
            "other:5432:db:user:wrong-host",
            "gopher:5432:db:user:wrong-port",
            "*:*:other:user:wrong-database",
            "*:*:*:other:wrong-user",
            "a:b:c",
            "*:*:*:user:matched",
            "127.0.0.1:5432:db:user:later",
        };
        Assert.Equal("matched", KingbaseCredentials.Find(lines, "127.0.0.1", 5432, "db", "user"));
        Assert.Null(KingbaseCredentials.Find(lines, "127.0.0.1", 5432, "db", "someone"));
        Assert.Null(KingbaseCredentials.Find(new[] { ":5432:db:user:secret" }, "127.0.0.1", 5432, "db", "user"));
    }

    [Fact]
    public void EscapesRestoreColonsAndBackslashesAndThePasswordMayKeepColons()
    {
        var lines = new[] { "host\\:name:15432:data\\\\base:user:p:a\\:ss" };
        Assert.Equal("p:a:ss", KingbaseCredentials.Find(lines, "host:name", 15432, "data\\base", "user"));
        Assert.Null(KingbaseCredentials.Find(lines, "host:name", 15432, "data", "user"));
    }

    [Fact]
    public void ResolutionPrefersTheExplicitPasswordThenTheEnvironmentThenThePassfile()
    {
        var path = Write("127.0.0.1:5432:db:user:file-secret");
        try
        {
            var settings = new KingbaseConnectionStringBuilder
            {
                Host = "127.0.0.1", Port = 5432, Database = "db", Username = "user", Passfile = path,
            };
            Assert.Equal("explicit", KingbaseCredentials.Resolve(Copy(settings, "explicit", path), Environment));
            Assert.Equal("environment", KingbaseCredentials.Resolve(settings, Environment));
            Assert.Equal("file-secret", KingbaseCredentials.Resolve(settings, NoEnvironment));
            Assert.Equal("file-secret", KingbaseCredentials.Resolve(Copy(settings, "", ""), PassfileEnvironment(path)));
            Assert.Equal("", KingbaseCredentials.Resolve(Copy(settings, "", ""), NoEnvironment));
            Assert.Equal("file-secret", KingbaseCredentials.Resolve(Copy(settings, "", path), NoEnvironment));
        }
        finally { File.Delete(path); }
    }

    static KingbaseConnectionStringBuilder Copy(KingbaseConnectionStringBuilder settings, string password, string passfile) =>
        new(settings.ConnectionString) { Password = password, Passfile = passfile };

    static string Environment(string name) => name == KingbaseCredentials.PasswordVariable ? "environment" : "";

    static string NoEnvironment(string name) => "";

    static Func<string, string?> PassfileEnvironment(string path) => name => name == KingbaseCredentials.PassfileVariable ? path : "";

    static string Write(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "kbconnector-passfile-" + Guid.NewGuid().ToString("N") + ".conf");
        File.WriteAllText(path, content + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        // A passfile is private by contract, and the default umask on Unix would make it group readable.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }
}
