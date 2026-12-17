using System.Data;
using KingbaseConnector.Protocol;

namespace KingbaseConnector;

/// <summary>
/// A refcursor resource bound to the connection session and transaction that produced it. FetchAsync buffers rows;
/// FetchStreamingAsync uses sequential network reads. Closing the parent reader is required before fetching on the same connection.
/// </summary>
public sealed class KingbaseCursor
{
    readonly KingbaseConnection _connection;
    readonly PgPhysicalSession _session;
    readonly long _generation;
    readonly KingbaseTransaction? _transaction;
    int _closed;

    internal KingbaseCursor(KingbaseConnection connection, PgPhysicalSession session, long generation, string name,
        KingbaseTransaction? transaction)
    {
        _connection = connection;
        _session = session;
        _generation = generation;
        _transaction = transaction;
        Name = name;
    }

    /// <summary>The server cursor name.</summary>
    public string Name { get; }

    /// <summary>True while the originating connection session/transaction still owns this cursor and it is not closed.</summary>
    public bool IsValid => Volatile.Read(ref _closed) == 0 && _connection.OwnsCursor(_session, _generation, _transaction);

    /// <summary>True while the same open connection session still owns this cursor and it is not closed; holdable fetches use this after transaction completion.</summary>
    public bool IsHoldableValid => Volatile.Read(ref _closed) == 0 && _connection.OwnsCursorSession(_session, _generation);

    /// <summary>Fetches forward rows into a buffered reader; zero fetches all remaining rows.</summary>
    public async Task<KingbaseDataReader> FetchAsync(int count = 0, CancellationToken cancellationToken = default)
        => await FetchAsync(count, backward: false, streaming: false, cancellationToken).ConfigureAwait(false);

    /// <summary>Fetches backward rows into a buffered reader; zero fetches all remaining rows. Requires a scrollable server cursor.</summary>
    public async Task<KingbaseDataReader> FetchBackwardAsync(int count = 0, CancellationToken cancellationToken = default)
        => await FetchAsync(count, backward: true, streaming: false, cancellationToken).ConfigureAwait(false);

    async Task<KingbaseDataReader> FetchAsync(int count, bool backward, bool streaming, CancellationToken cancellationToken)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (!IsValid) throw new InvalidOperationException("The Kingbase refcursor is no longer valid on this connection.");
        using var command = new KingbaseCommand(FetchSql(count, backward), _connection);
        return await command.ExecuteReaderAsync(streaming ? CommandBehavior.SequentialAccess : CommandBehavior.Default,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Fetches forward rows into a sequential-access reader; zero fetches all remaining rows.</summary>
    public async Task<KingbaseDataReader> FetchStreamingAsync(int count = 0, CancellationToken cancellationToken = default)
        => await FetchAsync(count, backward: false, streaming: true, cancellationToken).ConfigureAwait(false);

    /// <summary>Fetches backward rows into a sequential-access reader; zero fetches all remaining rows. Requires a scrollable server cursor.</summary>
    public async Task<KingbaseDataReader> FetchBackwardStreamingAsync(int count = 0, CancellationToken cancellationToken = default)
        => await FetchAsync(count, backward: true, streaming: true, cancellationToken).ConfigureAwait(false);

    /// <summary>Fetches forward rows for a server cursor declared WITH HOLD, including after its originating transaction completed.</summary>
    public async Task<KingbaseDataReader> FetchHoldableAsync(int count = 0, CancellationToken cancellationToken = default)
        => await FetchHoldableAsync(count, backward: false, streaming: false, cancellationToken).ConfigureAwait(false);

    /// <summary>Fetches forward rows from a holdable cursor into a sequential-access reader.</summary>
    public async Task<KingbaseDataReader> FetchHoldableStreamingAsync(int count = 0, CancellationToken cancellationToken = default)
        => await FetchHoldableAsync(count, backward: false, streaming: true, cancellationToken).ConfigureAwait(false);

    /// <summary>Fetches backward rows from a holdable scrollable cursor; the server owns scrollability and holdability validation.</summary>
    public async Task<KingbaseDataReader> FetchHoldableBackwardAsync(int count = 0, CancellationToken cancellationToken = default)
        => await FetchHoldableAsync(count, backward: true, streaming: false, cancellationToken).ConfigureAwait(false);

    /// <summary>Fetches backward rows from a holdable scrollable cursor into a sequential-access reader.</summary>
    public async Task<KingbaseDataReader> FetchHoldableBackwardStreamingAsync(int count = 0, CancellationToken cancellationToken = default)
        => await FetchHoldableAsync(count, backward: true, streaming: true, cancellationToken).ConfigureAwait(false);

    async Task<KingbaseDataReader> FetchHoldableAsync(int count, bool backward, bool streaming, CancellationToken cancellationToken)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (!IsHoldableValid) throw new InvalidOperationException("The Kingbase holdable refcursor is no longer valid on this connection.");
        using var command = new KingbaseCommand(FetchSql(count, backward), _connection);
        return await command.ExecuteReaderAsync(streaming ? CommandBehavior.SequentialAccess : CommandBehavior.Default,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Fetches the row at a one-based absolute position (negative counts from the end; zero selects no row). Requires a scrollable server cursor.</summary>
    public Task<KingbaseDataReader> FetchAbsoluteAsync(long position, CancellationToken cancellationToken = default)
        => FetchPositionAsync("ABSOLUTE " + position.ToString(System.Globalization.CultureInfo.InvariantCulture), streaming: false, cancellationToken);

    /// <summary>Fetches the row at a one-based absolute position into a sequential-access reader. Requires a scrollable server cursor.</summary>
    public Task<KingbaseDataReader> FetchAbsoluteStreamingAsync(long position, CancellationToken cancellationToken = default)
        => FetchPositionAsync("ABSOLUTE " + position.ToString(System.Globalization.CultureInfo.InvariantCulture), streaming: true, cancellationToken);

    /// <summary>Fetches the first row into a buffered reader. Requires a scrollable server cursor.</summary>
    public Task<KingbaseDataReader> FetchFirstAsync(CancellationToken cancellationToken = default)
        => FetchPositionAsync("FIRST", streaming: false, cancellationToken);

    /// <summary>Fetches the first row into a sequential-access reader. Requires a scrollable server cursor.</summary>
    public Task<KingbaseDataReader> FetchFirstStreamingAsync(CancellationToken cancellationToken = default)
        => FetchPositionAsync("FIRST", streaming: true, cancellationToken);

    /// <summary>Fetches the last row into a buffered reader. Requires a scrollable server cursor.</summary>
    public Task<KingbaseDataReader> FetchLastAsync(CancellationToken cancellationToken = default)
        => FetchPositionAsync("LAST", streaming: false, cancellationToken);

    /// <summary>Fetches the last row into a sequential-access reader. Requires a scrollable server cursor.</summary>
    public Task<KingbaseDataReader> FetchLastStreamingAsync(CancellationToken cancellationToken = default)
        => FetchPositionAsync("LAST", streaming: true, cancellationToken);

    async Task<KingbaseDataReader> FetchPositionAsync(string position, bool streaming, CancellationToken cancellationToken)
    {
        if (!IsValid) throw new InvalidOperationException("The Kingbase refcursor is no longer valid on this connection.");
        using var command = new KingbaseCommand(
            "FETCH " + position + " FROM \"" + Name.Replace("\"", "\"\"") + "\"", _connection);
        return await command.ExecuteReaderAsync(streaming ? CommandBehavior.SequentialAccess : CommandBehavior.Default,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes the server cursor when it is still valid; an already invalid cursor is a no-op.</summary>
    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        if (!_connection.OwnsCursor(_session, _generation, _transaction)) return;
        using var command = new KingbaseCommand(
            "CLOSE \"" + Name.Replace("\"", "\"\"") + "\"", _connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes a holdable server cursor after transaction completion; non-holdable or already-gone cursors keep the server error.</summary>
    public async Task CloseHoldableAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        if (!_connection.OwnsCursorSession(_session, _generation)) return;
        using var command = new KingbaseCommand("CLOSE \"" + Name.Replace("\"", "\"\"") + "\"", _connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public override string ToString() => Name;

    string FetchSql(int count, bool backward) =>
        (count == 0 ? "FETCH " + (backward ? "BACKWARD" : "FORWARD") + " ALL" :
            "FETCH " + (backward ? "BACKWARD " : "FORWARD ") + count.ToString(System.Globalization.CultureInfo.InvariantCulture)) +
        " FROM \"" + Name.Replace("\"", "\"\"") + "\"";
}
