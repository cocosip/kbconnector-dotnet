using System.Data;
using System.Security.Cryptography.X509Certificates;
using KingbaseConnector;
using KingbaseConnector.Tests;

namespace KingbaseConnector.IntegrationTests;

/// <summary>Real-server TLS acceptance: both encryption modes produce an encrypted session through the driver.</summary>
public sealed class TlsLiveTests
{
    [LiveTlsTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task RequireAndVerifyFullProduceEncryptedSessions(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        var root = Environment.GetEnvironmentVariable("KINGBASE_TEST_TLS_CA");
        if (string.IsNullOrWhiteSpace(root) || !System.IO.File.Exists(root))
            throw new InvalidOperationException("Required LIVE TLS CA file is not configured.");
        foreach (var (sslMode, certificate) in new[] { (KingbaseSslMode.Require, ""), (KingbaseSslMode.VerifyFull, root) })
        {
            settings.SslMode = sslMode;
            settings.RootCertificate = certificate;
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var command = new KingbaseCommand(
                "SELECT ssl, version FROM pg_catalog.pg_stat_ssl WHERE pid = pg_catalog.pg_backend_pid()", connection);
            using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.True(reader.GetBoolean(0));
            Assert.StartsWith("TLS", reader.GetString(1), StringComparison.Ordinal);
        }
    });

    [LiveTlsTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task VerifyFullRejectsAnUntrustedRoot(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KINGBASE_TEST_TLS_CA")))
            throw new InvalidOperationException("Required LIVE TLS CA file is not configured.");
        using var unrelated = new TlsTestCertificates();
        using var root = new TlsCertificateFile(unrelated.Root.Export(X509ContentType.Cert));
        settings.SslMode = KingbaseSslMode.VerifyFull;
        settings.RootCertificate = root.Path;
        using var connection = new KingbaseConnection(settings.ConnectionString);
        await Assert.ThrowsAnyAsync<Exception>(() => connection.OpenAsync(token));
        Assert.Equal(ConnectionState.Closed, connection.State);
    });
}
