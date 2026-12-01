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

    EventCounter? _commandDuration;
    EventCounter? _copyDuration;

    // Sampled counters are the only metrics surface available on every target framework without a package.
    // They are created when a listener asks for counters, so the polling group sees them from its first tick.
    protected override void OnEventCommand(EventCommandEventArgs command)
    {
        if (command.Command != EventCommand.Enable || _commandDuration is not null) return;
        if (command.Arguments?.ContainsKey("EventCounterIntervalSec") != true) return;
        _commandDuration = new EventCounter("command.duration", this);
        _copyDuration = new EventCounter("copy.duration", this);
    }

    /// <summary>Records one completed or failed command attempt, in milliseconds.</summary>
    internal void RecordCommandDuration(double milliseconds) => _commandDuration?.WriteMetric((float)milliseconds);

    /// <summary>Records one retired COPY stream lifetime, in milliseconds.</summary>
    internal void RecordCopyDuration(double milliseconds) => _copyDuration?.WriteMetric((float)milliseconds);

    [Event(101, Level = EventLevel.Informational, Message = "Connection {0} opened in {1} mode (pooled: {2}).")]
    public void ConnectionOpened(int id, string mode, bool pooled)
    {
        if (IsEnabled()) WriteEvent(101, id, mode, pooled);
    }

    [Event(102, Level = EventLevel.Informational, Message = "Connection {0} closed.")]
    public void ConnectionClosed(int id)
    {
        if (IsEnabled()) WriteEvent(102, id);
    }

    [Event(103, Level = EventLevel.Warning, Message = "Connection {0} was retired as broken.")]
    public void ConnectionBroken(int id)
    {
        if (IsEnabled()) WriteEvent(103, id);
    }

    [Event(104, Level = EventLevel.Verbose, Message = "Pool {0} rented a lease ({1} sessions, {2} idle).")]
    public void PoolRented(int pool, int sessions, int idle)
    {
        if (IsEnabled()) WriteEvent(104, pool, sessions, idle);
    }

    [Event(105, Level = EventLevel.Verbose, Message = "Pool {0} reclaimed a lease ({1} sessions, {2} idle).")]
    public void PoolReturned(int pool, int sessions, int idle)
    {
        if (IsEnabled()) WriteEvent(105, pool, sessions, idle);
    }

    [Event(106, Level = EventLevel.Informational, Message = "Pool {0} was created with capacity {1}.")]
    public void PoolCreated(int pool, int maximum)
    {
        if (IsEnabled()) WriteEvent(106, pool, maximum);
    }

    [Event(107, Level = EventLevel.Informational, Message = "Pool {0} was disposed.")]
    public void PoolDisposed(int pool)
    {
        if (IsEnabled()) WriteEvent(107, pool);
    }

    [Event(108, Level = EventLevel.Informational, Message = "Command {0} started ({1}).")]
    public void CommandStarted(int id, string kind)
    {
        if (IsEnabled()) WriteEvent(108, id, kind);
    }

    [Event(109, Level = EventLevel.Informational, Message = "Command {0} finished ({1}, {2} ms, affected {3}, sqlstate {4}).")]
    public void CommandFinished(int id, string kind, long elapsedMilliseconds, int affected, string sqlState)
    {
        if (IsEnabled()) WriteEvent(109, id, kind, elapsedMilliseconds, affected, sqlState);
    }

    [Event(110, Level = EventLevel.Informational, Message = "Transaction {0} started ({1}, read-only: {2}).")]
    public void TransactionStarted(int id, string isolation, bool readOnly)
    {
        if (IsEnabled()) WriteEvent(110, id, isolation, readOnly);
    }

    [Event(111, Level = EventLevel.Informational, Message = "Transaction {0} ended ({1}).")]
    public void TransactionEnded(int id, string outcome)
    {
        if (IsEnabled()) WriteEvent(111, id, outcome);
    }

    [Event(112, Level = EventLevel.Informational, Message = "Copy {0} started ({1} {2}).")]
    public void CopyStarted(int id, string format, string direction)
    {
        if (IsEnabled()) WriteEvent(112, id, format, direction);
    }

    [Event(113, Level = EventLevel.Informational, Message = "Copy {0} finished ({1} {2}, {3} ms, {4} rows, sqlstate {5}).")]
    public void CopyFinished(int id, string format, string direction, long elapsedMilliseconds, long rows, string sqlState)
    {
        if (IsEnabled()) WriteEvent(113, id, format, direction, elapsedMilliseconds, rows, sqlState);
    }
}
