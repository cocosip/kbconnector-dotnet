using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E140: native MySQL greeting, handshake response and password scramble primitives.</summary>
public sealed class MySqlHandshakeTests
{
    static readonly byte[] Seed = Encoding.ASCII.GetBytes("12345678901234567890");
    const uint Capabilities = PgMySqlHandshake.LongPassword | PgMySqlHandshake.ConnectWithDb |
        PgMySqlHandshake.Protocol41 | PgMySqlHandshake.Transactions |
        PgMySqlHandshake.SecureConnection | PgMySqlHandshake.PluginAuth;

    static byte[] Greeting(string plugin = PgMySqlHandshake.NativePassword, bool includeSecondSeed = true)
    {
        var bytes = new List<byte> { 10 };
        bytes.AddRange(Encoding.ASCII.GetBytes("8.0.0-test\0"));
        bytes.AddRange(BitConverter.GetBytes(7u));
        bytes.AddRange(Seed.AsSpan(0, 8).ToArray());
        bytes.Add(0);
        bytes.Add(unchecked((byte)Capabilities)); bytes.Add(unchecked((byte)(Capabilities >> 8)));
        bytes.Add(45); bytes.Add(2); bytes.Add(0);
        bytes.Add((byte)(Capabilities >> 16)); bytes.Add((byte)(Capabilities >> 24));
        bytes.Add(21); bytes.AddRange(new byte[10]);
        if (includeSecondSeed)
        {
            bytes.AddRange(Seed.AsSpan(8).ToArray()); bytes.Add(0);
            bytes.AddRange(Encoding.ASCII.GetBytes(plugin)); bytes.Add(0);
        }
        return bytes.ToArray();
    }

    [Fact]
    public void ParsesGreetingAndBuildsHandshakeResponse()
    {
        var greeting = PgMySqlHandshake.ParseGreeting(Greeting());
        Assert.Equal("8.0.0-test", greeting.ServerVersion);
        Assert.Equal(7u, greeting.ConnectionId);
        Assert.Equal(Seed, greeting.Seed);
        Assert.Equal(Capabilities, greeting.Capabilities);
        Assert.Equal(PgMySqlHandshake.NativePassword, greeting.AuthPlugin);
        var response = PgMySqlHandshake.BuildHandshakeResponse(greeting, "user", "appdb", "secret");
        Assert.Equal(Capabilities, BitConverter.ToUInt32(response, 0));
        Assert.Equal(33, response[8]);
        Assert.Equal("user\0", Encoding.UTF8.GetString(response, 32, 5));
        var native = PgMySqlHandshake.Scramble(PgMySqlHandshake.NativePassword, "secret", Seed);
        Assert.Equal(20, response[37]);
        Assert.Equal(native, response.Skip(38).Take(20).ToArray());
        Assert.Equal("appdb\0mysql_native_password\0", Encoding.UTF8.GetString(response, 58, response.Length - 58));
    }

    [Fact]
    public void ScramblesMatchIndependentVectorsAndCachingPluginIsSelectable()
    {
        Assert.Equal("0f8b9033e0897c0a8338ebe3dea9010dda47ab56",
            Convert.ToHexString(PgMySqlHandshake.Scramble(PgMySqlHandshake.NativePassword, "secret", Seed)).ToLowerInvariant());
        Assert.Equal("51ecd6dedbd34d5445c0a190d4f51acf0d23b94db66c91f3f789faa9193751cd",
            Convert.ToHexString(PgMySqlHandshake.Scramble(PgMySqlHandshake.CachingSha2Password, "secret", Seed)).ToLowerInvariant());
        Assert.Empty(PgMySqlHandshake.Scramble(PgMySqlHandshake.NativePassword, "", Seed));
        var greeting = PgMySqlHandshake.ParseGreeting(Greeting(PgMySqlHandshake.CachingSha2Password));
        var response = PgMySqlHandshake.BuildHandshakeResponse(greeting, "user", "appdb", "secret");
        Assert.EndsWith("caching_sha2_password\0", Encoding.UTF8.GetString(response));
        Assert.Equal(32, response[37]);
    }

    [Fact]
    public void RejectsMalformedGreetingsAndUnsupportedPlugins()
    {
        Assert.Throws<IOException>(() => PgMySqlHandshake.ParseGreeting(Array.Empty<byte>()));
        Assert.Throws<IOException>(() => PgMySqlHandshake.ParseGreeting(new byte[] { 9 }));
        Assert.Throws<IOException>(() => PgMySqlHandshake.ParseGreeting(new byte[] { 10, 0 }));
        Assert.Throws<IOException>(() => PgMySqlHandshake.ParseGreeting(new byte[] { 10, (byte)'x', 0, 1 }));
        var bad = Greeting(PgMySqlHandshake.NativePassword);
        bad[bad.Length - 1] = 1;
        Assert.Throws<IOException>(() => PgMySqlHandshake.ParseGreeting(bad));
        var greeting = PgMySqlHandshake.ParseGreeting(Greeting());
        Assert.Throws<NotSupportedException>(() => PgMySqlHandshake.Scramble("unknown", "secret", Seed));
        Assert.Throws<ArgumentException>(() => PgMySqlHandshake.Scramble(PgMySqlHandshake.NativePassword, "secret", Array.Empty<byte>()));
        Assert.Throws<NotSupportedException>(() => PgMySqlHandshake.BuildHandshakeResponse(greeting, "u", "d", "p", "unknown"));
        var noDb = PgMySqlHandshake.ParseGreeting(Greeting(includeSecondSeed: false));
        Assert.Equal("", noDb.AuthPlugin);
    }
}
