using System.Data;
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
        var candidate = new PendingEnlisted(_session, _lease);
        if (!enlistment.TryDetach(candidate)) return false;
        pending = candidate;
        _session = null; _lease = null; _transaction = null;
        _systemTransaction = null; _systemEnlistment = null;
        return true;
    }

    void CommitEnlisted(SystemTransactionEnlistment enlistment)
    {
        KingbaseTransaction? local = null;
        PendingEnlisted? pending;
        lock (_sync)
        {
            pending = enlistment.TryTakePending();
            if (pending is null)
            {
                if (!ReferenceEquals(_systemEnlistment, enlistment) || _transaction is null)
                    throw new InvalidOperationException("The enlisted transaction is no longer active.");
                local = _transaction;
                _systemTransaction = null; _systemEnlistment = null;
            }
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
        lock (_sync)
        {
            pending = enlistment.TryTakePending();
            if (pending is null && ReferenceEquals(_systemEnlistment, enlistment))
            {
                local = _transaction;
                _systemTransaction = null; _systemEnlistment = null;
            }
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
        lock (_sync)
        {
            pending = enlistment.TryTakePending();
            if (pending is null && ReferenceEquals(_systemEnlistment, enlistment))
            {
                _systemTransaction = null; _systemEnlistment = null;
                try { _session?.Dispose(); } catch { }
            }
        }
        if (pending is not null) ReleasePending(pending, false);
    }

    static void ReleasePending(PendingEnlisted pending, bool reusable)
    {
        if (pending.Lease is not null) pending.Lease.ReturnAsync(reusable && pending.Session.IsUsable).GetAwaiter().GetResult();
        else pending.Session.Dispose();
    }

    sealed class PendingEnlisted(PgPhysicalSession session, PgSessionPool.Lease? lease)
    {
        internal PgPhysicalSession Session { get; } = session;
        internal PgSessionPool.Lease? Lease { get; } = lease;
    }

    sealed class SystemTransactionEnlistment(KingbaseConnection connection) : ISinglePhaseNotification
    {
        // 0 attached, 1 detached (a closed connection left its physical transaction pending), 2 taken, 3 failed
        readonly object _gate = new();
        readonly KingbaseConnection _connection = connection;
        int _state;
        PendingEnlisted? _pending;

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
        internal PendingEnlisted? TryTakePending()
        {
            lock (_gate)
            {
                if (_state != 1) return null;
                _state = 2;
                var pending = _pending;
                _pending = null;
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
