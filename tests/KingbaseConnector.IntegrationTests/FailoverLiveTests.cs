using System.Data;
using KingbaseConnector;

namespace KingbaseConnector.IntegrationTests;

/// <summary>A new physical connection tries the configured hosts in order.</summary>
public sealed class FailoverLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task FirstUnreachableHostFailsOverToTheSecond(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        var original = new KingbaseConnectionStringBuilder(settings.ConnectionString);
        var failover = new KingbaseConnectionStringBuilder(settings.ConnectionString)
        {
            Pooling = false,
            Timeout = 10,
            Host = "127.0.0.1," + original.Host
        };
        // Port 1 on loopback is expected to refuse immediately, so the second endpoint must be selected.
        failover["Port"] = "1," + original.Port;
        using var connection = new KingbaseConnection(failover.ConnectionString);
        await connection.OpenAsync(token);
        Assert.Equal(ConnectionState.Open, connection.State);
        using var command = new KingbaseCommand("SELECT 1", connection);
        Assert.Equal(1, Convert.ToInt32(await command.ExecuteScalarAsync(token), System.Globalization.CultureInfo.InvariantCulture));
    });
}
