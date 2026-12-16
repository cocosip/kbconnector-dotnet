using System.Data;
using System.Runtime.CompilerServices;
using System.Transactions;
using KingbaseConnector.Protocol;
using DataIsolation = System.Data.IsolationLevel;

namespace KingbaseConnector;

public sealed partial class KingbaseConnection
{
    Transaction? _systemTransaction;
    SystemTransactionEnlistment? _systemEnlistment;

    /// <summary>Explicit enlistment of an open connection in a system transaction (X04).</summary>
    public override void EnlistTransaction(Transaction? transaction)
    {
        if (transaction is null)
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                if (_systemTransaction is not null)
                    throw new InvalidOperationException("The connection is enlisted in a system transaction; complete it instead of clearing enlistment.");
            }
            return;
        }
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_state != ConnectionState.Open)
                throw new InvalidOperationException("The Kingbase connection must be open to enlist in a system transaction.");
            if (ReferenceEquals(_systemTransaction, transaction)) return;
            if (_systemTransaction is not null)
                throw new InvalidOperationException("The connection is already enlisted in another system transaction.");
            if (_transaction is not null)
                throw new InvalidOperationException("The connection already has an active local transaction.");
            if (transaction.TransactionInformation.Status != TransactionStatus.Active)
                throw new InvalidOperationException("The system transaction is not active.");
        }
        // An ambient TransactionScope defaults to Serializable; Unspecified is normalized like a local transaction.
        var isolation = transaction.IsolationLevel switch
        {
            System.Transactions.IsolationLevel.Unspecified or System.Transactions.IsolationLevel.ReadCommitted => DataIsolation.ReadCommitted,
            System.Transactions.IsolationLevel.RepeatableRead => DataIsolation.RepeatableRead,
            System.Transactions.IsolationLevel.Serializable => DataIsolation.Serializable,
            _ => throw new NotSupportedException("The system transaction isolation level has no exact supported Kingbase PG mapping.")
        };
        var local = BeginLocalTransactionAsync(isolation, CancellationToken.None).GetAwaiter().GetResult();
        var enlistment = new SystemTransactionEnlistment(this);
        lock (_sync)
        {
            if (_state != ConnectionState.Open || !ReferenceEquals(_transaction, local) || _systemTransaction is not null)
            {
                try { local.Rollback(); } catch { }
                throw new InvalidOperationException("The connection changed while enlisting in the system transaction.");
            }
            _systemTransaction = transaction;
            _systemEnlistment = enlistment;
        }
        try { transaction.EnlistVolatile(enlistment, EnlistmentOptions.None); }
        catch
        {
            lock (_sync)
            {
                if (ReferenceEquals(_systemEnlistment, enlistment)) { _systemEnlistment = null; _systemTransaction = null; }
            }
            try { local.Rollback(); } catch { }
            throw;
        }
    }

    // Called under _sync while the connection owns its local transaction and no command or reader is active.
    bool TryDetachEnlisted(out PendingEnlisted? pending)
    {
        pending = null;
        if (_systemEnlistment is not { } enlistment || _systemTransaction?.TransactionInformation.Status != TransactionStatus.Active ||
            _transaction is null || _session is not { IsUsable: true } || _command is not null || _reader is not null || _reloading)
            return false;
        var candidate = new PendingEnlisted(_session, _lease, _settings.GetPoolKey(), _transaction.IsolationLevel);
        if (!enlistment.TryDetach(candidate)) return false;
        PendingEnlistments.GetValue(_systemTransaction!, _ => new DetachedEnlistments()).Add(enlistment);
        pending = candidate;
        _session = null; _lease = null; _transaction = null;
        _systemTransaction = null; _systemEnlistment = null;
        return true;
    }

    bool TryDetachMySqlEnlisted(out PendingMySqlEnlisted? pending)
    {
        pending = null;
        if (_systemEnlistment is not { } enlistment || _systemTransaction?.TransactionInformation.Status != TransactionStatus.Active ||
            _transaction is null || _mySqlSession is not { IsUsable: true } || _command is not null || _reader is not null || _reloading)
            return false;
        var candidate = new PendingMySqlEnlisted(_mySqlSession, _mySqlLease, _settings.GetPoolKey(), _transaction.IsolationLevel);
        if (!enlistment.TryDetachMySql(candidate)) return false;
        PendingEnlistments.GetValue(_systemTransaction!, _ => new DetachedEnlistments()).Add(enlistment);
        pending = candidate;
        _mySqlSession = null; _mySqlLease = null; _transaction = null;
        _systemTransaction = null; _systemEnlistment = null;
        return true;
    }

    void CommitEnlisted(SystemTransactionEnlistment enlistment)
    {
        KingbaseTransaction? local = null;
        PendingEnlisted? pending;
        PendingMySqlEnlisted? mySqlPending;
        lock (_sync)
        {
            pending = enlistment.TryTakePending();
            mySqlPending = enlistment.TryTakePendingMySql();
            if (pending is null && mySqlPending is null)
            {
                if (!ReferenceEquals(_systemEnlistment, enlistment) || _transaction is null)
                    throw new InvalidOperationException("The enlisted transaction is no longer active.");
                local = _transaction;
                _systemTransaction = null; _systemEnlistment = null;
            }
        }
        if (mySqlPending is not null)
        {
            var reusable = false;
            try
            {
                mySqlPending.Session.QueryManyAsync("COMMIT", CancellationToken.None).GetAwaiter().GetResult();
                reusable = mySqlPending.Session.IsUsable;
            }
            finally { ReleasePending(mySqlPending, reusable); }
            return;
        }
        if (pending is not null)
        {
            var reusable = false;
            try
            {
                pending.Session.Queries.ExecuteAsync("COMMIT", CancellationToken.None).GetAwaiter().GetResult();
                reusable = pending.Session.IsUsable;
            }
            finally { ReleasePending(pending, reusable); }
            return;
        }
        local!.Commit();
    }

    void RollbackEnlisted(SystemTransactionEnlistment enlistment)
    {
        KingbaseTransaction? local = null;
        PendingEnlisted? pending;
        PendingMySqlEnlisted? mySqlPending;
        lock (_sync)
        {
            pending = enlistment.TryTakePending();
            mySqlPending = enlistment.TryTakePendingMySql();
            if (pending is null && mySqlPending is null && ReferenceEquals(_systemEnlistment, enlistment))
            {
                local = _transaction;
                _systemTransaction = null; _systemEnlistment = null;
            }
        }
        if (mySqlPending is not null)
        {
            try { mySqlPending.Session.QueryManyAsync("ROLLBACK", CancellationToken.None).GetAwaiter().GetResult(); }
            catch { }
            finally { ReleasePending(mySqlPending, mySqlPending.Session.IsUsable); }
            return;
        }
        if (pending is not null)
        {
            try { pending.Session.Queries.ExecuteAsync("ROLLBACK", CancellationToken.None).GetAwaiter().GetResult(); }
            catch { }
            finally { ReleasePending(pending, pending.Session.IsUsable); }
            return;
        }
        if (local is not null)
        {
            try { local.Rollback(); } catch { }
        }
    }

    void ForgetEnlisted(SystemTransactionEnlistment enlistment)
    {
        PendingEnlisted? pending;
        PendingMySqlEnlisted? mySqlPending;
        lock (_sync)
        {
            pending = enlistment.TryTakePending();
            mySqlPending = enlistment.TryTakePendingMySql();
            if (pending is null && mySqlPending is null && ReferenceEquals(_systemEnlistment, enlistment))
            {
                _systemTransaction = null; _systemEnlistment = null;
                try { _session?.Dispose(); _mySqlSession?.Dispose(); _mySqlSession = null; } catch { }
            }
        }
        if (mySqlPending is not null) ReleasePending(mySqlPending, false);
        if (pending is not null) ReleasePending(pending, false);
    }

    static SystemTransactionEnlistment? TryClaimPendingEnlisted(KingbaseConnection connection, Transaction transaction, string key, out PendingEnlisted? pending)
    {
        pending = null;
        return PendingEnlistments.TryGetValue(transaction, out var list) ? list.Claim(connection, key, out pending) : null;
    }

    static SystemTransactionEnlistment? TryClaimPendingMySqlEnlisted(KingbaseConnection connection, Transaction transaction, string key,
        out PendingMySqlEnlisted? pending)
    {
        pending = null;
        return PendingEnlistments.TryGetValue(transaction, out var list) ? list.ClaimMySql(connection, key, out pending) : null;
    }

    void AttachClaimedEnlisted(Transaction transaction, SystemTransactionEnlistment enlistment, PendingEnlisted pending)
    {
        var local = new KingbaseTransaction(this, pending.Isolation);
        local.Start(pending.Isolation switch
        {
            DataIsolation.RepeatableRead => "REPEATABLE READ",
            DataIsolation.Serializable => "SERIALIZABLE",
            _ => "READ COMMITTED"
        }, false);
        lock (_sync)
        {
            _transaction = local;
            _systemTransaction = transaction;
            _systemEnlistment = enlistment;
        }
    }

    void AttachClaimedMySqlEnlisted(Transaction transaction, SystemTransactionEnlistment enlistment, PendingMySqlEnlisted pending)
    {
        var local = new KingbaseTransaction(this, pending.Isolation);
        local.Start(pending.Isolation switch
        {
            DataIsolation.RepeatableRead => "REPEATABLE READ",
            DataIsolation.Serializable => "SERIALIZABLE",
            _ => "READ COMMITTED"
        }, false);
        lock (_sync)
        {
            _transaction = local;
            _systemTransaction = transaction;
            _systemEnlistment = enlistment;
        }
    }

    static readonly ConditionalWeakTable<Transaction, DetachedEnlistments> PendingEnlistments = new();

    sealed class DetachedEnlistments
    {
        readonly List<SystemTransactionEnlistment> _items = new();
        internal void Add(SystemTransactionEnlistment enlistment)
        {
            lock (_items) if (!_items.Contains(enlistment)) _items.Add(enlistment);
        }
        internal SystemTransactionEnlistment? Claim(KingbaseConnection connection, string key, out PendingEnlisted? pending)
        {
            pending = null;
            lock (_items)
            {
                foreach (var enlistment in _items)
                    if (enlistment.TryClaim(connection, key, out pending)) return enlistment;
            }
            return null;
        }
        internal SystemTransactionEnlistment? ClaimMySql(KingbaseConnection connection, string key, out PendingMySqlEnlisted? pending)
        {
            pending = null;
            lock (_items)
            {
                foreach (var enlistment in _items)
                    if (enlistment.TryClaimMySql(connection, key, out pending)) return enlistment;
            }
            return null;
        }
    }

    static void ReleasePending(PendingEnlisted pending, bool reusable)
    {
        if (pending.Lease is not null) pending.Lease.ReturnAsync(reusable && pending.Session.IsUsable).GetAwaiter().GetResult();
        else pending.Session.Dispose();
    }

    static void ReleasePending(PendingMySqlEnlisted pending, bool reusable)
    {
        if (pending.Lease is not null) pending.Lease.ReturnAsync(reusable && pending.Session.IsUsable).GetAwaiter().GetResult();
        else pending.Session.Dispose();
    }

    sealed class PendingEnlisted(PgPhysicalSession session, PgSessionPool.Lease? lease, string key, DataIsolation isolation)
    {
        internal PgPhysicalSession Session { get; } = session;
        internal PgSessionPool.Lease? Lease { get; } = lease;
        internal string Key { get; } = key;
        internal DataIsolation Isolation { get; } = isolation;
    }

    sealed class PendingMySqlEnlisted(PgMySqlSession session, PgMySqlPool.Lease? lease, string key, DataIsolation isolation)
    {
        internal PgMySqlSession Session { get; } = session;
        internal PgMySqlPool.Lease? Lease { get; } = lease;
        internal string Key { get; } = key;
        internal DataIsolation Isolation { get; } = isolation;
    }

    sealed class SystemTransactionEnlistment(KingbaseConnection connection) : ISinglePhaseNotification
    {
        // 0 attached, 1 detached (a closed connection left its physical transaction pending), 2 taken, 3 failed
        readonly object _gate = new();
        KingbaseConnection _connection = connection;
        int _state;
        PendingEnlisted? _pending;
        PendingMySqlEnlisted? _mySqlPending;

        internal bool TryDetach(PendingEnlisted pending)
        {
            lock (_gate)
            {
                if (_state != 0) return false;
                _state = 1;
                _pending = pending;
                return true;
            }
        }
        internal bool TryDetachMySql(PendingMySqlEnlisted pending)
        {
            lock (_gate)
            {
                if (_state != 0) return false;
                _state = 1;
                _mySqlPending = pending;
                return true;
            }
        }
        internal bool TryClaim(KingbaseConnection connection, string key, out PendingEnlisted? pending)
        {
            lock (_gate)
            {
                pending = null;
                if (_state != 1 || _pending is null || !string.Equals(_pending.Key, key, StringComparison.Ordinal)) return false;
                pending = _pending;
                _pending = null;
                _connection = connection;
                _state = 0;
                return true;
            }
        }
        internal bool TryClaimMySql(KingbaseConnection connection, string key, out PendingMySqlEnlisted? pending)
        {
            lock (_gate)
            {
                pending = null;
                if (_state != 1 || _mySqlPending is null || !string.Equals(_mySqlPending.Key, key, StringComparison.Ordinal)) return false;
                pending = _mySqlPending;
                _mySqlPending = null;
                _connection = connection;
                _state = 0;
                return true;
            }
        }
        internal bool TryRestore(PendingEnlisted pending)
        {
            lock (_gate)
            {
                if (_state != 0 || _pending is not null) return false;
                _pending = pending;
                _state = 1;
                return true;
            }
        }
        internal bool TryRestoreMySql(PendingMySqlEnlisted pending)
        {
            lock (_gate)
            {
                if (_state != 0 || _mySqlPending is not null) return false;
                _mySqlPending = pending;
                _state = 1;
                return true;
            }
        }
        internal PendingEnlisted? TryTakePending()
        {
            lock (_gate)
            {
                if (_state != 1 || _pending is null) return null;
                _state = 2;
                var pending = _pending;
                _pending = null;
                return pending;
            }
        }
        internal PendingMySqlEnlisted? TryTakePendingMySql()
        {
            lock (_gate)
            {
                if (_state != 1 || _mySqlPending is null) return null;
                _state = 2;
                var pending = _mySqlPending;
                _mySqlPending = null;
                return pending;
            }
        }
        internal void MarkFailed()
        {
            lock (_gate) if (_state is 0 or 1) _state = 3;
        }
        bool Active { get { lock (_gate) return _state is 0 or 1; } }

        public void Prepare(PreparingEnlistment preparingEnlistment)
        {
            if (Active) preparingEnlistment.Prepared();
            else preparingEnlistment.ForceRollback(new InvalidOperationException("The enlisted connection was closed before its transaction completed."));
        }
        public void Commit(Enlistment enlistment)
        {
            try { _connection.CommitEnlisted(this); }
            finally { enlistment.Done(); }
        }
        public void Rollback(Enlistment enlistment)
        {
            try { _connection.RollbackEnlisted(this); }
            finally { enlistment.Done(); }
        }
        public void InDoubt(Enlistment enlistment)
        {
            try { _connection.ForgetEnlisted(this); }
            finally { enlistment.Done(); }
        }
        public void SinglePhaseCommit(SinglePhaseEnlistment singlePhaseEnlistment)
        {
            try { _connection.CommitEnlisted(this); singlePhaseEnlistment.Committed(); }
            catch (Exception error) { singlePhaseEnlistment.Aborted(error); }
        }
    }
}
