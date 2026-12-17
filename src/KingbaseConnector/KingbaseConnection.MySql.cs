using System.Data;
using KingbaseConnector.Protocol;

namespace KingbaseConnector;

public sealed partial class KingbaseConnection
{
    internal bool IsMySqlConnection
    {
        get { lock (_sync) return _settings.WireProtocol == KingbaseWireProtocol.MySql; }
    }

    internal (PgMySqlSession Session, long Generation) BeginMySqlExecution(KingbaseCommand command, CancellationTokenSource cancel,
        KingbaseTransaction? transaction, KingbaseTransactionOperation operation)
    {
        lock (_sync)
        {
            while (_idleProbe is not null && ReferenceEquals(_command, _idleProbe))
            {
                Monitor.Wait(_sync);
                cancel.Token.ThrowIfCancellationRequested();
            }
            ThrowIfDisposed();
            if (_state != ConnectionState.Open || _mySqlSession is null)
                throw new InvalidOperationException("The Kingbase connection is not open.");
            if (_command is not null || _reader is not null) throw ActiveOperation();
            if (operation == KingbaseTransactionOperation.Begin)
            {
                if (_transaction is not null) throw new InvalidOperationException("A transaction is already active on this Kingbase connection.");
                _transaction = transaction;
            }
            else if ((transaction is not null && !ReferenceEquals(transaction, _transaction)) ||
                (operation != KingbaseTransactionOperation.None && transaction is null))
                throw new InvalidOperationException("The command transaction is not the active transaction on this connection.");
            _command = command;
            _operationCancel = cancel;
            return (_mySqlSession, _generation);
        }
    }

    internal void EndMySqlExecution(KingbaseCommand command, PgMySqlSession session, long generation)
    {
        lock (_sync)
            if (ReferenceEquals(_command, command) && ReferenceEquals(_mySqlSession, session) && _generation == generation)
            {
                _command = null;
                _operationCancel = null;
                Monitor.PulseAll(_sync);
        }
    }

    internal void PublishMySqlReader(KingbaseCommand command, PgMySqlSession session, long generation, KingbaseDataReader reader)
    {
        lock (_sync)
        {
            if (_state != ConnectionState.Open || !ReferenceEquals(_mySqlSession, session) || _generation != generation ||
                !ReferenceEquals(_command, command))
                throw new InvalidOperationException("The Kingbase command no longer owns its connection.");
            _reader = reader;
            _command = null;
            _operationCancel = null;
        }
    }

    internal void ReleaseMySqlReader(KingbaseDataReader reader, PgMySqlSession session, long generation, bool closeConnection)
    {
        var close = false;
        lock (_sync)
        {
            if (!ReferenceEquals(_mySqlSession, session) || _generation != generation || !ReferenceEquals(_reader, reader)) return;
            _reader = null;
            close = closeConnection && _closing is null;
        }
        if (close) CloseCoreAsync(disposing: false).GetAwaiter().GetResult();
    }

    internal void CompleteMySqlTransaction(KingbaseCommand command, PgMySqlSession session, long generation,
        KingbaseTransactionOperation operation)
    {
        if (operation is not (KingbaseTransactionOperation.Commit or KingbaseTransactionOperation.Rollback)) return;
        lock (_sync)
            if (ReferenceEquals(_command, command) && ReferenceEquals(_mySqlSession, session) && _generation == generation)
                _transaction = null;
    }

    internal void AbortMySqlExecution(KingbaseCommand command, PgMySqlSession session, long generation)
    {
        ConnectionState previous;
        PgMySqlPool.Lease? lease;
        var changed = false;
        lock (_sync)
        {
            if (!ReferenceEquals(_mySqlSession, session) || _generation != generation) return;
            previous = _state;
            _state = ConnectionState.Broken;
            _mySqlSession = null;
            lease = _mySqlLease; _mySqlLease = null; _mySqlPoolDirty = false;
            _transaction = null;
            _command = null;
            _operationCancel = null;
            Monitor.PulseAll(_sync);
            changed = true;
        }
        try
        {
            session.Dispose();
            lease?.ReturnAsync(canReset: false).GetAwaiter().GetResult();
        }
        finally
        {
            if (changed)
            {
                Notify(previous, ConnectionState.Broken);
                KingbaseConnectorEventSource.Log.ConnectionBroken(_id);
            }
        }
    }
}
