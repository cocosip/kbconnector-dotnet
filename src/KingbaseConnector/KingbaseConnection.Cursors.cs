using System.Data;
using KingbaseConnector.Protocol;

namespace KingbaseConnector;

public sealed partial class KingbaseConnection
{
    internal KingbaseCursor? CreateCursor(PgPhysicalSession session, long generation, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOf('\0') >= 0) return null;
        lock (_sync)
        {
            if (_state != ConnectionState.Open || !ReferenceEquals(_session, session) || _generation != generation)
                return null;
            return new KingbaseCursor(this, session, generation, name, _transaction);
        }
    }

    internal bool OwnsCursor(PgPhysicalSession session, long generation, KingbaseTransaction? transaction)
    {
        lock (_sync)
            return _state == ConnectionState.Open && ReferenceEquals(_session, session) && _generation == generation &&
                ReferenceEquals(_transaction, transaction);
    }

    internal bool OwnsCursorSession(PgPhysicalSession session, long generation)
    {
        lock (_sync)
            return _state == ConnectionState.Open && ReferenceEquals(_session, session) && _generation == generation;
    }
}
