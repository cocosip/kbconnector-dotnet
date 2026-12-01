using System.Globalization;
using Xunit.Sdk;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E92 LIVE acceptance: credentials resolve from PGPASSFILE, the passfile keyword and PGPASSWORD.</summary>
[Collection("LiveCredentialEnvironment")]
public sealed class CredentialSourceLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task LiveLoginResolvesCredentialsFromEnvironmentAndPassfile(KingbaseCompatibilityMode mode) =>
        Run(mode, async (settings, token) =>
        {
            // The private profile supplies the password; the case never writes it to a tracked file.
            var password = settings.Password;
            Assert.False(string.IsNullOrEmpty(password));
            var directory = Path.Combine(Path.GetTempPath(), "kbc-passfile-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var previousPassfile = Environment.GetEnvironmentVariable("PGPASSFILE");
            var previousPassword = Environment.GetEnvironmentVariable("PGPASSWORD");
            try
            {
                var passfile = Path.Combine(directory, "pgpass");
                var wrongFile = Path.Combine(directory, "pgpass-wrong");
                await File.WriteAllTextAsync(passfile, Entry(settings, password), token);
                await File.WriteAllTextAsync(wrongFile, Entry(settings, "not-the-password"), token);
                foreach (var file in new[] { passfile, wrongFile })
                {
                    if (OperatingSystem.IsWindows()) continue;
                    File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                var stripped = new KingbaseConnectionStringBuilder(settings.ConnectionString) { Password = string.Empty };
                Assert.Equal(string.Empty, stripped.Password);

                // PGPASSFILE alone: no explicit password, no passfile keyword.
                Environment.SetEnvironmentVariable("PGPASSFILE", passfile);
                Environment.SetEnvironmentVariable("PGPASSWORD", null);
                Assert.Equal(1, await ScalarAsync(stripped.ConnectionString, token));

                // The passfile keyword wins over a wrong PGPASSFILE. PGPASSWORD itself outranks every passfile,
                // so leaving it set would prove nothing about the keyword.
                Environment.SetEnvironmentVariable("PGPASSFILE", wrongFile);
                Environment.SetEnvironmentVariable("PGPASSWORD", null);
                var keyword = new KingbaseConnectionStringBuilder(stripped.ConnectionString) { Passfile = passfile };
                Assert.Equal(1, await ScalarAsync(keyword.ConnectionString, token));

                // PGPASSWORD alone wins over a wrong PGPASSFILE.
                Environment.SetEnvironmentVariable("PGPASSWORD", password);
                Assert.Equal(1, await ScalarAsync(stripped.ConnectionString, token));

                // Nothing configured: the login must fail, which proves the file was really consulted above.
                Environment.SetEnvironmentVariable("PGPASSFILE", null);
                Environment.SetEnvironmentVariable("PGPASSWORD", null);
                await Assert.ThrowsAsync<KingbaseException>(async () =>
                {
                    await using var connection = new KingbaseConnection(stripped.ConnectionString);
                    await connection.OpenAsync(token);
                });
            }
            finally
            {
                Environment.SetEnvironmentVariable("PGPASSFILE", previousPassfile);
                Environment.SetEnvironmentVariable("PGPASSWORD", previousPassword);
                try { Directory.Delete(directory, recursive: true); } catch { }
            }
        });

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ReplacedPassfileAppliesToTheNextPhysicalSession(KingbaseCompatibilityMode mode) =>
        Run(mode, async (settings, token) =>
        {
            var password = settings.Password;
            var directory = Path.Combine(Path.GetTempPath(), "kbc-rotation-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var previousPassfile = Environment.GetEnvironmentVariable("PGPASSFILE");
            var previousPassword = Environment.GetEnvironmentVariable("PGPASSWORD");
            try
            {
                var passfile = Path.Combine(directory, "pgpass");
                var stripped = new KingbaseConnectionStringBuilder(settings.ConnectionString) { Password = string.Empty };
                await WriteAsync(passfile, Entry(settings, password));
                Environment.SetEnvironmentVariable("PGPASSFILE", passfile);
                Environment.SetEnvironmentVariable("PGPASSWORD", null);

                // The first physical session reads the file at startup.
                await using var first = new KingbaseConnection(stripped.ConnectionString);
                await first.OpenAsync(token);
                Assert.Equal(1, await ScalarAsync(first, token));

                // A replaced file applies to the next physical session, and the open session keeps working.
                await WriteAsync(passfile, Entry(settings, "not-the-password"));
                var failure = await Assert.ThrowsAsync<KingbaseException>(async () =>
                {
                    await using var rotated = new KingbaseConnection(stripped.ConnectionString);
                    await rotated.OpenAsync(token);
                });
                Assert.Equal("28P01", failure.SqlState);
                Assert.Equal(1, await ScalarAsync(first, token));

                // Restoring the credential restores new logins.
                await WriteAsync(passfile, Entry(settings, password));
                await using var restored = new KingbaseConnection(stripped.ConnectionString);
                await restored.OpenAsync(token);
                Assert.Equal(1, await ScalarAsync(restored, token));
            }
            finally
            {
                Environment.SetEnvironmentVariable("PGPASSFILE", previousPassfile);
                Environment.SetEnvironmentVariable("PGPASSWORD", previousPassword);
                try { Directory.Delete(directory, recursive: true); } catch { }
            }
        });

    static async Task WriteAsync(string path, string contents)
    {
        await File.WriteAllTextAsync(path, contents);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    static async Task Run(KingbaseCompatibilityMode mode, Func<KingbaseConnectionStringBuilder, CancellationToken, Task> action)
    {
        var skip = LiveProfile.SkipReason(writes: false);
        if (skip is not null) return;
        var value = Environment.GetEnvironmentVariable("KINGBASE_TEST_" + mode.ToString().ToUpperInvariant());
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Required LIVE profile is not configured.");
        var settings = new KingbaseConnectionStringBuilder(value)
        {
            CompatibilityMode = KingbaseCompatibilityMode.Auto,
            Pooling = false,
            Timeout = 10,
            CommandTimeout = 10,
            CleanupTimeout = 5
        };
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            await action(settings, budget.Token);
        }
        catch (Exception error)
        {
            // Never attach the original exception: raw server text/assertion values may identify the deployment.
            var state = error switch
            {
                KingbaseException server => server.SqlState,
                OperationCanceledException when budget.IsCancellationRequested => "deadline",
                _ => "unavailable"
            };
            throw new XunitException($"LIVE {mode}: {error.GetType().Name}; SQLSTATE {state}. Private details are suppressed.");
        }
    }

    static string Entry(KingbaseConnectionStringBuilder settings, string password) =>
        string.Join(':', settings.Host, settings.Port.ToString(CultureInfo.InvariantCulture), settings.Database, settings.Username, password) + "\n";

    static async Task<int> ScalarAsync(string connectionString, CancellationToken token)
    {
        await using var connection = new KingbaseConnection(connectionString);
        await connection.OpenAsync(token);
        using var command = new KingbaseCommand("SELECT 1", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
    }

    static async Task<int> ScalarAsync(KingbaseConnection connection, CancellationToken token)
    {
        using var command = new KingbaseCommand("SELECT 1", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
    }
}

[CollectionDefinition("LiveCredentialEnvironment", DisableParallelization = true)]
public sealed class LiveCredentialEnvironmentCollection;
