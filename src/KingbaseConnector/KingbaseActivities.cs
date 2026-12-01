#if NET8_0_OR_GREATER
using System.Diagnostics;

namespace KingbaseConnector;

/// <summary>Command and COPY spans. A span is created only when a listener samples it, and it never carries SQL text or parameter values.</summary>
internal static class KingbaseActivities
{
    internal const string SourceName = "KingbaseConnector";
    internal static readonly ActivitySource Source = new(SourceName, "1.0.0");

    internal static Activity? StartCommand(string kind)
    {
        var activity = Source.StartActivity("kingbase.command", ActivityKind.Client);
        if (activity is null) return null;
        activity.SetTag("db.system.name", "kingbase");
        activity.SetTag("db.operation.name", kind);
        return activity;
    }

    internal static Activity? StartCopy(string format, string direction)
    {
        var activity = Source.StartActivity("kingbase.copy", ActivityKind.Client);
        if (activity is null) return null;
        activity.SetTag("db.system.name", "kingbase");
        activity.SetTag("db.operation.name", "copy");
        activity.SetTag("kingbase.copy.format", format);
        activity.SetTag("kingbase.copy.direction", direction);
        return activity;
    }

    internal static void Succeeded(Activity? activity) => activity?.SetStatus(ActivityStatusCode.Ok);

    internal static void Failed(Activity? activity, string sqlState)
    {
        if (activity is null) return;
        if (sqlState.Length != 0) activity.SetTag("db.response.status_code", sqlState);
        activity.SetStatus(ActivityStatusCode.Error, sqlState.Length == 0 ? null : sqlState);
    }
}
#endif
