using System.Net.Sockets;
using System.Text;
using KingbaseConnector.Protocol;
using static KingbaseConnector.ProtocolTests.PgTestPeer;
using static KingbaseConnector.ProtocolTests.PublicExecutionTests;

namespace KingbaseConnector.ProtocolTests;

public sealed class PgSm3StartupTests
{
    [Theory]
    [InlineData(false, "user", "password", "01020304", "sm36ae8fd2f107617981f171b2293ed0d07ac78dfd0f31efe5639c525d4e60ed946")]
    [InlineData(true, "应用", "密码", "00FF8001", "sm31d2262b9ba3491cf963dc82b1d4f0be870620168b1862b4c5bed2a5b6f05e3e0")]
    [InlineData(false, "uuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuuu", "密码", "deadbeef", "sm32c9091f7a121435acd3f323dbd063a8ce9d9e0e436454582c7a3f5cb21fd9df9")]
    public async Task PublicOpenCompletesSm3BeforeIdentityCatalogAndExecution(bool sync, string username, string password, string saltHex, string expected)
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var settings = Settings(listener); settings.Username = username; settings.Password = password;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await ReadStartupAsync(stream, guard.Token);
            await stream.WriteAsync(Frame('R', Join(Int32(13), Convert.FromHexString(saltHex))), guard.Token);
            var body = await PgScramStartupTests.ReadPassword(stream, guard.Token);
            Assert.Equal(68, body.Length);
            Assert.Equal(0, body[^1]);
            Assert.Equal(Encoding.ASCII.GetBytes(expected), body[..^1]);
            await Initialize(stream, guard.Token, readStartup: false);
            await PoolExecutionTests.Query(stream, "SELECT 7", uint.MaxValue, guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(settings.ConnectionString);
        if (sync) connection.Open(); else await connection.OpenAsync(guard.Token);
        using var command = new KingbaseCommand("SELECT 7", connection);
        Assert.Equal(7, await command.ExecuteScalarAsync(guard.Token));
        await connection.CloseAsync();
        await peer.WaitAsync(guard.Token);
    }

    [Fact]
    public async Task MalformedSm3ChallengeNeverPublishesOpenOrSendsPassword()
    {
        using var listener = Listen(); using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await ReadStartupAsync(stream, guard.Token);
            await stream.WriteAsync(Frame('R', Join(Int32(13), new byte[] { 1, 2, 3 })), guard.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], guard.Token));
        }, guard.Token);
        using var connection = new KingbaseConnection(Settings(listener).ConnectionString);
        var error = await Assert.ThrowsAnyAsync<IOException>(() => connection.OpenAsync(guard.Token));
        Assert.DoesNotContain("private-", error.ToString());
        Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
        await peer.WaitAsync(guard.Token);
    }
}
