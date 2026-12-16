using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

public sealed class PgSm3Tests
{
    [Fact]
    public void HashAndHmacMatchTheStandardAbcVector()
    {
        Assert.Equal("66c7f0f462eeedd9d1f2d46bdc10e4e24167c4875cf2f7a2297da02b8f4ba8e0",
            Convert.ToHexString(PgSm3.Hash(Encoding.ASCII.GetBytes("abc"))).ToLowerInvariant());
        Assert.Equal("2549e6cf6c368f6a8ce9ec11347a1e437bb24914e9a6228c907ff5175a56442e",
            Convert.ToHexString(PgSm3.Derive(Encoding.UTF8.GetBytes("pencil"), Convert.FromBase64String("W22ZaJ0SNY7soEsUEjb6gQ=="), 4096)).ToLowerInvariant());
        Assert.Equal("8685d44b27b3fcf7726775b30577f2cd2453a562d8c610ede986ef25b8adfeed",
            Convert.ToHexString(PgSm3.Hmac(Convert.FromHexString("2549e6cf6c368f6a8ce9ec11347a1e437bb24914e9a6228c907ff5175a56442e"),
                Encoding.ASCII.GetBytes("Client Key"))).ToLowerInvariant());
    }
}
