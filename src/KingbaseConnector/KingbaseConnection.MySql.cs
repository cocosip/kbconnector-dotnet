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
        KingbaseTransaction? transaction)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_state != ConnectionState.Open || _mySqlSession is null)
                throw new InvalidOperationException("The Kingbase connection is not open.");
            if (_command is not null || _reader is not null) throw ActiveOperation();
            if (transaction is not null || _transaction is not null)
                throw new NotSupportedException("Transactions are not implemented for the native MySQL wire backend.");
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
}
