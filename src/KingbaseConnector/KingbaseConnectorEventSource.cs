using System.Diagnostics.Tracing;

namespace KingbaseConnector;

/// <summary>Lifecycle diagnostics for pools, connections and their leases.</summary>
/// <remarks>
/// Events carry source-assigned identifiers, compatibility-mode names and session counts only.
/// SQL text, parameter values, credentials, certificates and database names are never recorded.
/// </remarks>
[EventSource(Name = SourceName)]
public sealed class KingbaseConnectorEventSource : EventSource
{
    internal const string SourceName = "KingbaseConnector";

    /// <summary>The shared diagnostics source.</summary>
    public static readonly KingbaseConnectorEventSource Log = new();

    KingbaseConnectorEventSource() { }

    [Event(1, Level = EventLevel.Informational, Message = "Connection {0} opened in {1} mode (pooled: {2}).")]
    public void ConnectionOpened(int id, string mode, bool pooled)
    {
        if (IsEnabled()) WriteEvent(1, id, mode, pooled);
    }

    [Event(2, Level = EventLevel.Informational, Message = "Connection {0} closed.")]
    public void ConnectionClosed(int id)
    {
        if (IsEnabled()) WriteEvent(2, id);
    }

    [Event(3, Level = EventLevel.Warning, Message = "Connection {0} was retired as broken.")]
    public void ConnectionBroken(int id)
    {
        if (IsEnabled()) WriteEvent(3, id);
    }

    [Event(4, Level = EventLevel.Verbose, Message = "Pool {0} rented a lease ({1} sessions, {2} idle).")]
    public void PoolRented(int pool, int sessions, int idle)
    {
        if (IsEnabled()) WriteEvent(4, pool, sessions, idle);
    }

    [Event(5, Level = EventLevel.Verbose, Message = "Pool {0} reclaimed a lease ({1} sessions, {2} idle).")]
    public void PoolReturned(int pool, int sessions, int idle)
    {
        if (IsEnabled()) WriteEvent(5, pool, sessions, idle);
    }
}
