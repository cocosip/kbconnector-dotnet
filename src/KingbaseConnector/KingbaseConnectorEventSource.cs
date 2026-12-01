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

    [Event(6, Level = EventLevel.Informational, Message = "Pool {0} was created with capacity {1}.")]
    public void PoolCreated(int pool, int maximum)
    {
        if (IsEnabled()) WriteEvent(6, pool, maximum);
    }

    [Event(7, Level = EventLevel.Informational, Message = "Pool {0} was disposed.")]
    public void PoolDisposed(int pool)
    {
        if (IsEnabled()) WriteEvent(7, pool);
    }

    [Event(8, Level = EventLevel.Informational, Message = "Command {0} started ({1}).")]
    public void CommandStarted(int id, string kind)
    {
        if (IsEnabled()) WriteEvent(8, id, kind);
    }

    [Event(9, Level = EventLevel.Informational, Message = "Command {0} finished ({1}, {2} ms, affected {3}, sqlstate {4}).")]
    public void CommandFinished(int id, string kind, long elapsedMilliseconds, int affected, string sqlState)
    {
        if (IsEnabled()) WriteEvent(9, id, kind, elapsedMilliseconds, affected, sqlState);
    }

    [Event(10, Level = EventLevel.Informational, Message = "Transaction {0} started ({1}, read-only: {2}).")]
    public void TransactionStarted(int id, string isolation, bool readOnly)
    {
        if (IsEnabled()) WriteEvent(10, id, isolation, readOnly);
    }

    [Event(11, Level = EventLevel.Informational, Message = "Transaction {0} ended ({1}).")]
    public void TransactionEnded(int id, string outcome)
    {
        if (IsEnabled()) WriteEvent(11, id, outcome);
    }

    [Event(12, Level = EventLevel.Informational, Message = "Copy {0} started ({1} {2}).")]
    public void CopyStarted(int id, string format, string direction)
    {
        if (IsEnabled()) WriteEvent(12, id, format, direction);
    }

    [Event(13, Level = EventLevel.Informational, Message = "Copy {0} finished ({1} {2}, {3} ms, {4} rows, sqlstate {5}).")]
    public void CopyFinished(int id, string format, string direction, long elapsedMilliseconds, long rows, string sqlState)
    {
        if (IsEnabled()) WriteEvent(13, id, format, direction, elapsedMilliseconds, rows, sqlState);
    }
}
