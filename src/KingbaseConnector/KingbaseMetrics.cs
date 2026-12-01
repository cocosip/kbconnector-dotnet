#if NET8_0_OR_GREATER
using System.Diagnostics.Metrics;

namespace KingbaseConnector;

/// <summary>Command and COPY duration/row instruments. A measurement is taken only while a listener has enabled the instrument.</summary>
internal static class KingbaseMetrics
{
    internal const string MeterName = "KingbaseConnector";
    internal static readonly Meter Meter = new(MeterName, "1.0.0");
    internal static readonly Histogram<double> Duration =
        Meter.CreateHistogram<double>("db.client.operation.duration", "s", "Duration of a command or COPY exchange in seconds.");
    internal static readonly Histogram<long> CopyRows =
        Meter.CreateHistogram<long>("kingbase.copy.rows", "{row}", "Rows transferred by a COPY exchange.");

    static readonly KeyValuePair<string, object?> System =
        new("db.system.name", "kingbase");

    internal static void CommandFinished(string kind, double seconds, string sqlState)
    {
        if (!Duration.Enabled) return;
        var operation = new KeyValuePair<string, object?>("db.operation.name", kind);
        if (sqlState.Length == 0) Duration.Record(seconds, System, operation);
        else Duration.Record(seconds, System, operation, new KeyValuePair<string, object?>("error.type", sqlState));
    }

    internal static void CopyFinished(string format, string direction, double seconds, long rows, string sqlState)
    {
        if (!Duration.Enabled) return;
        var tags = new[]
        {
            System,
            new KeyValuePair<string, object?>("db.operation.name", "copy"),
            new KeyValuePair<string, object?>("kingbase.copy.format", format),
            new KeyValuePair<string, object?>("kingbase.copy.direction", direction),
            new KeyValuePair<string, object?>("error.type", sqlState.Length == 0 ? null : sqlState)
        };
        Duration.Record(seconds, tags);
        if (rows >= 0 && CopyRows.Enabled) CopyRows.Record(rows, tags);
    }
}
#endif
