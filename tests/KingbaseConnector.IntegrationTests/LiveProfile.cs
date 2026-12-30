using KingbaseConnector.Protocol;
using System.Runtime.CompilerServices;
using Xunit.Sdk;

namespace KingbaseConnector.IntegrationTests;

internal static class LiveProfile
{
    internal static Task RunPg(Func<KingbaseConnectionStringBuilder, CancellationToken, Task> action) =>
        Run(KingbaseCompatibilityMode.PostgreSql, action);

    internal static async Task Run(KingbaseCompatibilityMode mode,
        Func<KingbaseConnectionStringBuilder, CancellationToken, Task> action)
    {
        try
        {
            var variable = "KINGBASE_TEST_" + mode.ToString().ToUpperInvariant();
            var value = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Required LIVE profile is not configured.");
            var settings = new KingbaseConnectionStringBuilder(value)
            {
                CompatibilityMode = KingbaseCompatibilityMode.Auto,
                Pooling = false,
                // The shared server needs more than the former 10 s for multi-megabyte stream commands while the
                // parallel LIVE suite runs; the budget below still aborts a genuinely stuck test.
                Timeout = 10,
                CommandTimeout = 60,
                CleanupTimeout = 5
            };
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            await action(settings, budget.Token);
        }
        catch (Exception error)
        {
            // Never attach the original exception: raw server text/assertion values may identify the deployment.
            var state = error switch
            {
                KingbaseException server => server.SqlState,
                PgQueryException query => query.ServerError.SqlState,
                PgStartupException startup => startup.ServerError.SqlState,
                _ => "unavailable"
            };
            throw new XunitException($"LIVE {mode}: {error.GetType().Name}; SQLSTATE {state}. Private details are suppressed.");
        }
    }

    internal static string? SkipReason(bool writes) =>
        Environment.GetEnvironmentVariable("KINGBASE_TEST_LIVE") != "1" ? "LIVE not enabled." :
        writes && Environment.GetEnvironmentVariable("KINGBASE_TEST_WRITES") != "1" ? "LIVE temporary-table writes not enabled." : null;

    internal static string? SkipTlsReason() =>
        SkipReason(false) ?? (Environment.GetEnvironmentVariable("KINGBASE_TEST_TLS") != "1" ? "LIVE TLS not enabled." : null);

    internal static string? SkipAuthReason() =>
        SkipTlsReason() ?? (Environment.GetEnvironmentVariable("KINGBASE_TEST_AUTH") != "1" ? "LIVE authentication profiles not enabled." : null);

    internal static string? SkipDifferentialReason() =>
        SkipReason(false) ?? (Environment.GetEnvironmentVariable("KINGBASE_TEST_DIFFERENTIAL") != "1" ? "LIVE differential testing not enabled." : null);

    internal static async Task RunAuth(KingbaseCompatibilityMode mode, string method,
        Func<KingbaseConnectionStringBuilder, CancellationToken, Task> action)
    {
        try
        {
            var variable = "KINGBASE_TEST_AUTH_" + mode.ToString().ToUpperInvariant() + "_" + method;
            var value = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Required LIVE authentication profile is not configured.");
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
        catch (Exception error)
        {
            var state = error switch
            {
                KingbaseException server => server.SqlState,
                PgQueryException query => query.ServerError.SqlState,
                PgStartupException startup => startup.ServerError.SqlState,
                _ => "unavailable"
            };
            throw new XunitException($"LIVE auth {mode}/{method}: {error.GetType().Name}; SQLSTATE {state}. Private details are suppressed.");
        }
    }
}

internal sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute(
        bool writes = false,
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber) => Skip = LiveProfile.SkipReason(writes);
}

internal sealed class LiveTheoryAttribute : TheoryAttribute
{
    public LiveTheoryAttribute(
        bool writes = false,
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber) => Skip = LiveProfile.SkipReason(writes);
}

internal sealed class LiveTlsTheoryAttribute : TheoryAttribute
{
    public LiveTlsTheoryAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber) => Skip = LiveProfile.SkipTlsReason();
}

internal sealed class LiveAuthTheoryAttribute : TheoryAttribute
{
    public LiveAuthTheoryAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber) => Skip = LiveProfile.SkipAuthReason();
}

internal sealed class LiveDifferentialFactAttribute : FactAttribute
{
    public LiveDifferentialFactAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber) => Skip = LiveProfile.SkipDifferentialReason();
}

internal sealed class LiveDifferentialTheoryAttribute : TheoryAttribute
{
    public LiveDifferentialTheoryAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber) => Skip = LiveProfile.SkipDifferentialReason();
}
