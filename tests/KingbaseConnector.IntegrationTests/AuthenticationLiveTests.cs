using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>C08-C13 LIVE acceptance: server-requested auth methods and real mutual TLS.</summary>
public sealed class AuthenticationLiveTests
{
    [LiveAuthTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql, "PASSWORD")]
    [InlineData(KingbaseCompatibilityMode.PostgreSql, "MD5")]
    [InlineData(KingbaseCompatibilityMode.PostgreSql, "SM3")]
    [InlineData(KingbaseCompatibilityMode.PostgreSql, "SCRAM_SM3")]
    [InlineData(KingbaseCompatibilityMode.Oracle, "PASSWORD")]
    [InlineData(KingbaseCompatibilityMode.Oracle, "MD5")]
    [InlineData(KingbaseCompatibilityMode.Oracle, "SM3")]
    [InlineData(KingbaseCompatibilityMode.Oracle, "SCRAM_SM3")]
    [InlineData(KingbaseCompatibilityMode.MySql, "PASSWORD")]
    [InlineData(KingbaseCompatibilityMode.MySql, "MD5")]
    [InlineData(KingbaseCompatibilityMode.MySql, "SM3")]
    [InlineData(KingbaseCompatibilityMode.MySql, "SCRAM_SM3")]
    [InlineData(KingbaseCompatibilityMode.SqlServer, "PASSWORD")]
    [InlineData(KingbaseCompatibilityMode.SqlServer, "MD5")]
    [InlineData(KingbaseCompatibilityMode.SqlServer, "SM3")]
    [InlineData(KingbaseCompatibilityMode.SqlServer, "SCRAM_SM3")]
    public Task PasswordBasedMethodsAuthenticateAndRejectWrongPassword(KingbaseCompatibilityMode mode, string method) =>
        LiveProfile.RunAuth(mode, method, async (settings, token) =>
        {
            using (var connection = new KingbaseConnection(settings.ConnectionString))
            {
                await connection.OpenAsync(token);
                using var command = new KingbaseCommand("SELECT current_user", connection);
                Assert.Equal(settings.Username, await command.ExecuteScalarAsync(token));
                Assert.Equal(ConnectionState.Open, connection.State);
            }
            var wrong = new KingbaseConnectionStringBuilder(settings.ConnectionString)
            {
                Password = "kb-wrong-" + Guid.NewGuid().ToString("N")
            };
            using (var connection = new KingbaseConnection(wrong.ConnectionString))
            {
                var error = await Assert.ThrowsAsync<KingbaseException>(() => connection.OpenAsync(token));
                Assert.Equal("28P01", error.SqlState);
                Assert.Equal(ConnectionState.Closed, connection.State);
            }
        });

    [LiveAuthTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql, "CERT_PFX")]
    [InlineData(KingbaseCompatibilityMode.PostgreSql, "CERT_PEM")]
    [InlineData(KingbaseCompatibilityMode.PostgreSql, "CERT_COMBINED")]
    [InlineData(KingbaseCompatibilityMode.Oracle, "CERT_PFX")]
    [InlineData(KingbaseCompatibilityMode.Oracle, "CERT_PEM")]
    [InlineData(KingbaseCompatibilityMode.Oracle, "CERT_COMBINED")]
    [InlineData(KingbaseCompatibilityMode.MySql, "CERT_PFX")]
    [InlineData(KingbaseCompatibilityMode.MySql, "CERT_PEM")]
    [InlineData(KingbaseCompatibilityMode.MySql, "CERT_COMBINED")]
    [InlineData(KingbaseCompatibilityMode.SqlServer, "CERT_PFX")]
    [InlineData(KingbaseCompatibilityMode.SqlServer, "CERT_PEM")]
    [InlineData(KingbaseCompatibilityMode.SqlServer, "CERT_COMBINED")]
    public Task ClientCertificatesAuthenticateOverMutualTlsAndMissingCertificateIsRejected(
        KingbaseCompatibilityMode mode, string variant) =>
        LiveProfile.RunAuth(mode, variant, async (settings, token) =>
        {
            using (var connection = new KingbaseConnection(settings.ConnectionString))
            {
                await connection.OpenAsync(token);
                using var command = new KingbaseCommand("SELECT current_user", connection);
                Assert.Equal(settings.Username, await command.ExecuteScalarAsync(token));
            }
            var missing = new KingbaseConnectionStringBuilder(settings.ConnectionString)
            {
                ClientCertificate = string.Empty,
                ClientCertificatePassword = string.Empty,
                ClientKey = string.Empty
            };
            using (var connection = new KingbaseConnection(missing.ConnectionString))
            {
                var error = await Assert.ThrowsAsync<KingbaseException>(() => connection.OpenAsync(token));
                Assert.Equal("28000", error.SqlState);
                Assert.Equal(ConnectionState.Closed, connection.State);
            }
        });
}
