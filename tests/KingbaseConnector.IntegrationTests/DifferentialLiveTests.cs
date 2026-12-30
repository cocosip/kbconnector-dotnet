using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using KingbaseConnector.Tests.Differential;

namespace KingbaseConnector.IntegrationTests;

/// <summary>G08 opt-in acceptance: compare the new driver with one official Kdbndp.dll in isolated processes.</summary>
public sealed class DifferentialLiveTests
{
    [LiveDifferentialTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task BaselineSyntheticQueriesMatchOfficialDriver(KingbaseCompatibilityMode mode) =>
        RunBaseline(mode, async (settings, token) =>
        {
            var official = Environment.GetEnvironmentVariable("KINGBASE_TEST_DIFFERENTIAL_OFFICIAL");
            if (string.IsNullOrWhiteSpace(official) || !File.Exists(official))
                throw new InvalidOperationException("LIVE differential official Kdbndp.dll path is not configured.");
            var cases = BaselineCases();
            var oursRequest = new DifferentialRequest
            {
                ConnectionString = settings.ConnectionString,
                CommandTimeout = settings.CommandTimeout,
                Cases = cases
            };
            var officialRequest = new DifferentialRequest
            {
                ConnectionString = OfficialConnectionString(settings),
                CommandTimeout = settings.CommandTimeout,
                Cases = cases
            };
            var ours = await RunProbeAsync("ours", oursRequest, null, token);
            var baseline = await RunProbeAsync("official", officialRequest, official, token);
            Assert.Null(ours.OpenSqlState);
            Assert.Null(ours.OpenErrorType);
            Assert.Null(baseline.OpenSqlState);
            Assert.Null(baseline.OpenErrorType);
            var comparison = DifferentialComparer.Compare(baseline, ours);
            Assert.True(comparison.Equivalent, comparison.Describe("official", "ours"));
        });

    static async Task RunBaseline(KingbaseCompatibilityMode mode,
        Func<KingbaseConnectionStringBuilder, CancellationToken, Task> action)
    {
        var variable = "KINGBASE_TEST_" + mode.ToString().ToUpperInvariant();
        var value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Required LIVE profile is not configured.");
        var settings = new KingbaseConnectionStringBuilder(value)
        {
            CompatibilityMode = KingbaseCompatibilityMode.Auto,
            Pooling = false,
            Timeout = 10,
            CommandTimeout = 60,
            CleanupTimeout = 5
        };
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await action(settings, budget.Token);
    }

    static List<DifferentialCase> BaselineCases() =>
    [
        new DifferentialCase { Id = "scalar", Sql = "SELECT 1 AS n, 'abc'::pg_catalog.text AS t, NULL::pg_catalog.int4 AS z" },
        new DifferentialCase { Id = "numeric-bool-unicode", Sql = "SELECT 123.45::pg_catalog.numeric(10,2) AS d, true::pg_catalog.bool AS b, '汉字😀'::pg_catalog.text AS u" },
        new DifferentialCase { Id = "rows", Sql = "SELECT v.id, v.label FROM (VALUES (1::pg_catalog.int4,'a'::pg_catalog.text),(2::pg_catalog.int4,NULL),(3::pg_catalog.int4,'c'::pg_catalog.text)) AS v(id,label) ORDER BY v.id" },
        new DifferentialCase { Id = "empty", Sql = "SELECT 1 AS n WHERE false" },
        new DifferentialCase { Id = "decimal-param", Sql = "SELECT @p AS p", Parameters = [new DifferentialParameter { Name = "p", Kind = "decimal", Value = "123.45" }] },
        new DifferentialCase { Id = "text-param", Sql = "SELECT @p AS p", Parameters = [new DifferentialParameter { Name = "p", Kind = "text", Value = "汉字" }] },
        new DifferentialCase { Id = "int-param", Sql = "SELECT @p AS p", Parameters = [new DifferentialParameter { Name = "p", Kind = "int32", Value = "42" }] },
        new DifferentialCase { Id = "null-param", Sql = "SELECT @p AS p", Parameters = [new DifferentialParameter { Name = "p", Kind = "null", DbType = "Int32" }] },
        new DifferentialCase { Id = "error", Sql = "SELECT 1 FROM kb_missing_differential_table" }
    ];

    static string OfficialConnectionString(KingbaseConnectionStringBuilder settings)
    {
        var text = new StringBuilder();
        Append("Host", settings.Host);
        Append("Port", settings.Port.ToString(CultureInfo.InvariantCulture));
        Append("Database", settings.Database);
        Append("Username", settings.Username);
        Append("Password", settings.Password);
        if (settings.SslMode == KingbaseSslMode.Disable)
            Append("SSL Mode", "Disable");
        else
        {
            Append("SSL Mode", "Require");
            Append("Trust Server Certificate", "true");
        }
        return text.ToString().TrimEnd(';');

        void Append(string key, string value)
        {
            if (value.IndexOfAny([';', '"']) >= 0) value = "\"" + value.Replace("\"", "\"\"") + "\"";
            text.Append(key).Append('=').Append(value).Append(';');
        }
    }

    static async Task<DifferentialResponse> RunProbeAsync(string driver, DifferentialRequest request, string? official, CancellationToken token)
    {
        var probe = FindProbeAssembly() ?? throw new InvalidOperationException("The differential probe assembly is not built.");
        var directory = Path.Combine(Path.GetTempPath(), "kb-diff-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var requestPath = Path.Combine(directory, "request.json");
            var responsePath = Path.Combine(directory, "response.json");
            File.WriteAllText(requestPath, JsonSerializer.Serialize(request, new JsonSerializerOptions { WriteIndented = true }));
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add(probe);
            start.ArgumentList.Add("--request");
            start.ArgumentList.Add(requestPath);
            start.ArgumentList.Add("--response");
            start.ArgumentList.Add(responsePath);
            start.ArgumentList.Add("--driver");
            start.ArgumentList.Add(driver);
            if (official is not null)
            {
                start.ArgumentList.Add("--official");
                start.ArgumentList.Add(official);
            }
            using var process = Process.Start(start) ?? throw new InvalidOperationException("The differential probe process could not be started.");
            var stderr = process.StandardError.ReadToEndAsync(token);
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0 || !File.Exists(responsePath))
                throw new InvalidOperationException($"The differential probe failed for '{driver}' (exit {process.ExitCode}). {FirstLine(error)}");
            return JsonSerializer.Deserialize<DifferentialResponse>(File.ReadAllText(responsePath))
                ?? throw new InvalidOperationException("The differential probe returned no response.");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    static string? FindProbeAssembly()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "KingbaseConnector.slnx"))) root = root.Parent;
        if (root is null) return null;
        var directory = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var configuration = "Release";
        while (directory is not null)
        {
            if (string.Equals(directory.Parent?.Name, "bin", StringComparison.OrdinalIgnoreCase)) { configuration = directory.Name; break; }
            directory = directory.Parent;
        }
        var candidate = Path.Combine(root.FullName, "tests", "KingbaseConnector.DifferentialProbe", "bin", configuration, "net8.0",
            "KingbaseConnector.DifferentialProbe.dll");
        return File.Exists(candidate) ? candidate : null;
    }

    static string FirstLine(string text)
    {
        var value = text.Trim();
        var newline = value.IndexOfAny(['\r', '\n']);
        return (newline < 0 ? value : value.Substring(0, newline)).Replace("private details", "details");
    }
}
