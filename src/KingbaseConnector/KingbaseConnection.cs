using System.Data;
using System.Data.Common;
using KingbaseConnector.Protocol;
#if !NETSTANDARD2_0
using System.Diagnostics.CodeAnalysis;
#endif
namespace KingbaseConnector;
/// <summary>Owns one PG physical lease and its active command or buffered Reader.</summary>
public sealed partial class KingbaseConnection : DbConnection
{
    readonly object _sync = new();
    static int _nextId;
    readonly int _id = System.Threading.Interlocked.Increment(ref _nextId);
    readonly KingbaseDataSource? _owner;
    KingbaseConnectionStringBuilder _settings = new();
    PgPhysicalSession? _session;
    PgMySqlSession? _mySqlSession;
    PgMySqlPool.Lease? _mySqlLease;
    bool _mySqlPoolDirty;
    PgSessionPool.Lease? _lease;
    TaskCompletionSource<object?>? _closing;
    CancellationTokenSource? _opening;
    KingbaseCommand? _command;
    CancellationTokenSource? _operationCancel;
    KingbaseDataReader? _reader;
    KingbaseTransaction? _transaction;
    ConnectionState _state;
    long _generation;
    bool _disposed;
    bool _opened;
    bool _reloading;
    public KingbaseConnection() { }
    public KingbaseConnection(string connectionString) => ConnectionString = connectionString;
    public static void ClearPool(KingbaseConnection connection)
    {
        if (connection is null) throw new ArgumentNullException(nameof(connection));
        PgSessionPool? pool;
        PgMySqlPool? mySqlPool;
        KingbaseConnectionStringBuilder settings;
        lock (connection._sync)
        {
            if (!connection._settings.Pooling) return;
            pool = connection._lease?.Pool ?? connection._owner?.Pool;
            mySqlPool = connection._mySqlLease?.Pool ?? connection._owner?.MySqlPool;
            settings = new KingbaseConnectionStringBuilder(connection._settings.ConnectionString);
        }
        if (settings.WireProtocol == KingbaseWireProtocol.MySql) { if (mySqlPool is not null) mySqlPool.Clear(); else PgMySqlPoolRegistry.Clear(settings); return; }
        if (pool is not null) pool.Clear(); else PgPoolRegistry.Clear(settings);
    }
    public static void ClearAllPools() { PgPoolRegistry.ClearAll(); PgMySqlPoolRegistry.ClearAll(); }
    internal KingbaseConnection(string connectionString, KingbaseDataSource owner)
    {
        _settings = new KingbaseConnectionStringBuilder(connectionString);
        _owner = owner;
        _opened = true;
    }
#if !NETSTANDARD2_0
    [AllowNull]
#endif
    public override string ConnectionString
    {
        get { lock (_sync) return _opened ? _settings.GetRedactedConnectionString() : _settings.ConnectionString; }
        set
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                if (_owner is not null) throw new InvalidOperationException("A DataSource connection has immutable configuration; create another source.");
                if (_state != ConnectionState.Closed) throw new InvalidOperationException("Close the Kingbase connection before changing its configuration.");
                _settings = new KingbaseConnectionStringBuilder(value ?? "");
                _opened = false;
            }
        }
    }
    public override string Database { get { lock (_sync) return _settings.Database; } }
    public override string DataSource { get { lock (_sync) return _settings.Host; } }
    public override int ConnectionTimeout { get { lock (_sync) return _settings.Timeout; } }
    internal int DefaultCommandTimeout { get { lock (_sync) return _settings.CommandTimeout; } }
    internal int CleanupTimeout { get { lock (_sync) return _settings.CleanupTimeout; } }
    public override string ServerVersion
    {
        get
        {
            lock (_sync)
            {
                if (_mySqlSession is not null) return _mySqlSession.ServerVersion;
                return OpenSession().Identity.Version.RawText;
            }
        }
    }
    public override ConnectionState State { get { lock (_sync) return _state; } }
    protected override DbProviderFactory DbProviderFactory => KingbaseFactory.Instance;
    public override void Open() => OpenAsync(CancellationToken.None).GetAwaiter().GetResult();
    public override async Task OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool mySql;
        lock (_sync) { ThrowIfDisposed(); mySql = _settings.WireProtocol == KingbaseWireProtocol.MySql; }
        if (mySql) { await OpenMySqlAsync(cancellationToken).ConfigureAwait(false); return; }
        using var opening = _owner?.CreateOpening(cancellationToken) ?? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        string connectionString;
        KingbaseConnectionStringBuilder snapshot;
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_closing is not null) throw new InvalidOperationException("Kingbase connection cleanup is still active.");
            if (_state != ConnectionState.Closed) throw new InvalidOperationException("The Kingbase connection is not closed.");
            KingbaseDataSourceBuilder.ValidateExecutionSettings(_settings);
            connectionString = _settings.ConnectionString;
            snapshot = new KingbaseConnectionStringBuilder(connectionString);
            _opening = opening;
            _generation++;
            _state = ConnectionState.Connecting;
        }
        PgPhysicalSession? physical = null;
        PgSessionPool.Lease? lease = null;
        SystemTransactionEnlistment? claimedEnlistment = null;
        PendingEnlisted? claimedPending = null;
        System.Transactions.Transaction? ambient = System.Transactions.Transaction.Current;
        try
        {
            Notify(ConnectionState.Closed, ConnectionState.Connecting);
            if (ambient is not null)
                claimedEnlistment = TryClaimPendingEnlisted(this, ambient, snapshot.GetPoolKey(), out claimedPending);
            if (claimedPending is not null)
            {
                physical = claimedPending.Session;
                lease = claimedPending.Lease;
            }
            else if (snapshot.Pooling)
            {
                lease = await (_owner?.Pool is { } pool ? pool.RentAsync(opening.Token) : PgPoolRegistry.RentAsync(snapshot, opening.Token)).ConfigureAwait(false);
                physical = lease.Session;
            }
            else physical = await PgPhysicalSession.OpenAsync(connectionString, opening.Token, passwordProvider: _owner?.PasswordProvider).ConfigureAwait(false);
            if (!physical.Queries.Parameters.TryGetValue("client_encoding", out var encoding) || encoding != "UTF8")
                throw new NotSupportedException("The Kingbase session no longer reports UTF8 encoding.");
            if (_owner is null) Publish(); else _owner.PublishOpen(Publish);
            if (claimedPending is not null && claimedEnlistment is not null)
                AttachClaimedEnlisted(ambient!, claimedEnlistment, claimedPending);
            Notify(ConnectionState.Connecting, ConnectionState.Open);
            KingbaseConnectorEventSource.Log.ConnectionOpened(_id, _session!.Identity.EffectiveMode.ToString(), _lease is not null);
            // An ambient TransactionScope owns one local transaction from Open until the scope completes.
            if (claimedEnlistment is null && System.Transactions.Transaction.Current is { } current) EnlistTransaction(current);
            if (snapshot.KeepAlive > 0) StartIdleKeepAlive(snapshot.KeepAlive);

            void Publish()
            {
                lock (_sync)
                {
                    opening.Token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(_opening, opening) || _state != ConnectionState.Connecting)
                        throw new OperationCanceledException("Kingbase opening was closed.", opening.Token);
                    _session = physical;
                    _lease = lease; lease = null;
                    physical = null;
                    _state = ConnectionState.Open;
                    _opened = true;
                }
            }
        }
        catch (Exception error)
        {
            if (claimedPending is not null && claimedEnlistment is not null && physical is not null &&
                claimedEnlistment.TryRestore(claimedPending))
            {
                physical = null; lease = null; claimedPending = null; claimedEnlistment = null;
            }
            try { await CloseCoreAsync(disposing: false, failedOpening: opening).ConfigureAwait(false); } catch { }
            cancellationToken.ThrowIfCancellationRequested();
            _owner?.EnsureAvailable();
            if (error is PgStartupException startup) throw new KingbaseException(startup.ServerError);
            if (error is PgQueryException query) throw new KingbaseException(query.ServerError);
            throw;
        }
        finally
        {
            if (lease is not null) await lease.ReturnAsync(canReset: false).ConfigureAwait(false);
            else physical?.Dispose();
            lock (_sync) { if (ReferenceEquals(_opening, opening)) _opening = null; }
        }
    }
    async Task OpenMySqlAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var opening = _owner?.CreateOpening(cancellationToken) ?? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        KingbaseConnectionStringBuilder snapshot;
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_closing is not null) throw new InvalidOperationException("Kingbase connection cleanup is still active.");
            if (_state != ConnectionState.Closed) throw new InvalidOperationException("The Kingbase connection is not closed.");
            snapshot = new KingbaseConnectionStringBuilder(_settings.ConnectionString);
            snapshot.Validate();
            _opening = opening;
            _generation++;
            _state = ConnectionState.Connecting;
        }
        PgMySqlSession? session = null;
        PgMySqlPool.Lease? mySqlLease = null;
        SystemTransactionEnlistment? claimedEnlistment = null;
        PendingMySqlEnlisted? claimedPending = null;
        var ambient = System.Transactions.Transaction.Current;
        try
        {
            Notify(ConnectionState.Closed, ConnectionState.Connecting);
            if (ambient is not null)
                claimedEnlistment = TryClaimPendingMySqlEnlisted(this, ambient, snapshot.GetPoolKey(), out claimedPending);
            if (claimedPending is not null)
            {
                session = claimedPending.Session;
                mySqlLease = claimedPending.Lease;
            }
            else if (snapshot.Pooling)
            {
                mySqlLease = _owner?.MySqlPool is { } privatePool
                    ? await privatePool.RentAsync(opening.Token).ConfigureAwait(false)
                    : await PgMySqlPoolRegistry.RentAsync(snapshot, opening.Token).ConfigureAwait(false);
                session = mySqlLease.Session;
            }
            else session = await PgMySqlConnector.OpenAsync(snapshot.ConnectionString, opening.Token, _owner?.PasswordProvider).ConfigureAwait(false);
            lock (_sync)
            {
                opening.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_opening, opening) || _state != ConnectionState.Connecting)
                    throw new OperationCanceledException("Kingbase opening was closed.", opening.Token);
                _mySqlSession = session;
                _mySqlLease = mySqlLease; mySqlLease = null;
                _mySqlPoolDirty = false;
                session = null;
                _state = ConnectionState.Open;
                _opened = true;
            }
            Notify(ConnectionState.Connecting, ConnectionState.Open);
            if (claimedPending is not null && claimedEnlistment is not null)
                AttachClaimedMySqlEnlisted(ambient!, claimedEnlistment, claimedPending);
            else if (System.Transactions.Transaction.Current is { } current) EnlistTransaction(current);
            if (snapshot.KeepAlive > 0) StartIdleKeepAlive(snapshot.KeepAlive);
        }
        catch (Exception error)
        {
            if (claimedPending is not null && claimedEnlistment is not null && session is not null &&
                claimedEnlistment.TryRestoreMySql(claimedPending))
            {
                session = null;
                mySqlLease = null;
                claimedPending = null;
                claimedEnlistment = null;
            }
            try { await CloseCoreAsync(disposing: false, failedOpening: opening).ConfigureAwait(false); } catch { }
            cancellationToken.ThrowIfCancellationRequested();
            throw error is PgMySqlException mysql ? mysql.ToPublicException() : error;
        }
        finally
        {
            if (session is not null)
            {
                if (mySqlLease is not null) await mySqlLease.ReturnAsync(canReset: false).ConfigureAwait(false);
                else session.Dispose();
            }
            lock (_sync) { if (ReferenceEquals(_opening, opening)) _opening = null; }
        }
    }
    public override void Close() => CloseCore(disposing: false);
    void CloseCore(bool disposing, CancellationTokenSource? failedOpening = null,
        KingbaseDataReader? expectedReader = null, PgPhysicalSession? expectedSession = null, long expectedGeneration = 0,
        KingbaseTransaction? expectedTransaction = null) =>
        CloseCoreAsync(disposing, failedOpening, expectedReader, expectedSession, expectedGeneration, expectedTransaction).GetAwaiter().GetResult();
    Task CloseCoreAsync(bool disposing, CancellationTokenSource? failedOpening = null,
        KingbaseDataReader? expectedReader = null, PgPhysicalSession? expectedSession = null, long expectedGeneration = 0,
        KingbaseTransaction? expectedTransaction = null)
    {
        PgPhysicalSession? physical;
        PgMySqlSession? mySql;
        PgMySqlPool.Lease? mySqlLease;
        bool mySqlPoolDirty;
        PgSessionPool.Lease? lease;
        CancellationTokenSource? opening;
        CancellationTokenSource? operationCancel;
        KingbaseDataReader? reader;
        ConnectionState previous;
        bool hadCommand;
        bool hadTransaction;
        TaskCompletionSource<object?> completion;
        CancellationTokenSource? idleProbeCts;
        Task? idleProbeLoop;
        lock (_sync)
        {
            if (failedOpening is not null && !ReferenceEquals(_opening, failedOpening)) return Task.CompletedTask;
            if (expectedTransaction is not null && !ReferenceEquals(_transaction, expectedTransaction)) return Task.CompletedTask;
            if (expectedReader is not null && (!ReferenceEquals(_reader, expectedReader) ||
                !ReferenceEquals(_session, expectedSession) || _generation != expectedGeneration)) return Task.CompletedTask;
            if (disposing) _disposed = true;
            if (_closing is not null) return _closing.Task;
            if (_state == ConnectionState.Closed && _opening is null) return Task.CompletedTask;
            completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _closing = completion;
            // Closing an idle enlisted connection keeps its physical transaction for the system transaction.
            if (failedOpening is null && expectedReader is null && expectedTransaction is null)
            {
                if (!TryDetachEnlisted(out _) && !TryDetachMySqlEnlisted(out _))
                {
                    if (_systemEnlistment is { } abandoned)
                    {
                        abandoned.MarkFailed();
                        _systemTransaction = null; _systemEnlistment = null;
                    }
                }
            }
            previous = _state;
            physical = _session; _session = null;
            mySql = _mySqlSession; _mySqlSession = null;
            mySqlLease = _mySqlLease; _mySqlLease = null;
            mySqlPoolDirty = _mySqlPoolDirty; _mySqlPoolDirty = false;
            if (physical is { IsUsable: true }) { physical.Queries.NotificationHandler = null; physical.Queries.NoticeHandler = null; }
            _callbackFailure = null;
            lease = _lease; _lease = null;
            opening = _opening; _opening = null;
            idleProbeCts = _idleProbeCts; _idleProbeCts = null;
            idleProbeLoop = _idleProbeLoop; _idleProbeLoop = null;
            _idleProbe = null;
            // A reload also holds the wire, so closing while it runs must not hand the session back as reusable.
            hadCommand = _command is not null || _reloading;
            hadTransaction = _transaction is not null;
            _command = null;
            _transaction = null;
            InvalidateLargeObjects();
            operationCancel = _operationCancel; _operationCancel = null;
            reader = _reader; _reader = null;
            _generation++;
            _state = ConnectionState.Closed;
            Monitor.PulseAll(_sync);
        }
        _ = CompleteClose();
        return completion.Task;

        async Task CompleteClose()
        {
            Exception? failure = null;
            var reusable = !hadCommand;
            try
            {
                try { opening?.Cancel(); } catch (ObjectDisposedException) { }
                try { idleProbeCts?.Cancel(); } catch (ObjectDisposedException) { }
                if (idleProbeLoop is not null) { try { await idleProbeLoop.ConfigureAwait(false); } catch { } }
                try { operationCancel?.Cancel(); } catch (ObjectDisposedException) { }
                if (reader?.IsStreaming == true)
                {
                    if (hadCommand) physical?.Dispose();
                    reader.CloseFromConnection();
                }
                else reader?.Close();
            }
            catch (Exception error) { reusable = false; failure = error; }
            try
            {
                if (lease is not null) await lease.ReturnAsync(reusable).ConfigureAwait(false);
                else physical?.Dispose();
                if (mySqlLease is not null)
                    await mySqlLease.ReturnAsync(reusable && !mySqlPoolDirty && !hadTransaction && mySql?.IsUsable == true).ConfigureAwait(false);
                else mySql?.Dispose();
            }
            catch (Exception error) { failure ??= error; }
            lock (_sync) { if (ReferenceEquals(_closing, completion)) _closing = null; }
            try { Notify(previous, ConnectionState.Closed); } catch (Exception error) { failure ??= error; }
            KingbaseConnectorEventSource.Log.ConnectionClosed(_id);
            if (failure is null) completion.TrySetResult(null); else completion.TrySetException(failure);
        }
    }
    public override void ChangeDatabase(string databaseName)
    {
        if (IsMySqlConnection) { ChangeMySqlDatabaseAsync(databaseName, CancellationToken.None).GetAwaiter().GetResult(); return; }
        lock (_sync)
        {
            OpenSession();
            if (_owner is not null) throw new InvalidOperationException("A DataSource connection has immutable configuration; create another source.");
            WaitForIdleProbe();
            if (_command is not null || _reader is not null || _reloading) throw ActiveOperation();
            if (_transaction is not null || _session!.Queries.TransactionStatus != PgTransactionStatus.Idle)
                throw new InvalidOperationException("Cannot change databases while a transaction is active.");
            var settings = new KingbaseConnectionStringBuilder(_settings.ConnectionString) { Database = databaseName };
            settings.Validate();
            _settings = settings;
        }
        Close();
        Open();
    }
#if !NETSTANDARD2_0
    public override Task ChangeDatabaseAsync(string databaseName, CancellationToken cancellationToken = default) =>
        IsMySqlConnection ? ChangeMySqlDatabaseAsync(databaseName, cancellationToken) : base.ChangeDatabaseAsync(databaseName, cancellationToken);
#endif
    async Task ChangeMySqlDatabaseAsync(string databaseName, CancellationToken token)
    {
        if (databaseName is null) throw new ArgumentNullException(nameof(databaseName));
        if (databaseName.Length == 0 || databaseName.Length > 64 || databaseName.IndexOf('\0') >= 0)
            throw new ArgumentException("The MySQL database name must contain 1 to 64 characters without NUL.", nameof(databaseName));
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_state != ConnectionState.Open || _mySqlSession is null)
                throw new InvalidOperationException("The Kingbase connection is not open.");
            if (_owner is not null) throw new InvalidOperationException("A DataSource connection has immutable configuration; create another source.");
            if (_command is not null || _reader is not null || _reloading) throw ActiveOperation();
            if (_transaction is not null) throw new InvalidOperationException("Cannot change databases while a transaction is active.");
        }
        token.ThrowIfCancellationRequested();
        var quoted = "`" + databaseName.Replace("`", "``") + "`";
        using (var command = new KingbaseCommand("USE " + quoted, this))
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        lock (_sync)
        {
            if (_state == ConnectionState.Open && _mySqlSession is not null)
            {
                var settings = new KingbaseConnectionStringBuilder(_settings.ConnectionString) { Database = databaseName };
                settings.Validate();
                _settings = settings;
                _mySqlPoolDirty = true;
            }
        }
    }
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => BeginLocalTransactionAsync(isolationLevel, CancellationToken.None).GetAwaiter().GetResult();
    /// <summary>Re-reads the server type catalog, for example after a type was dropped and recreated.</summary>
    public void ReloadTypes() => ReloadTypesAsync(CancellationToken.None).GetAwaiter().GetResult();
    /// <summary>Re-reads the server type catalog, for example after a type was dropped and recreated.</summary>
    public async Task ReloadTypesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PgPhysicalSession physical;
        long generation;
        lock (_sync)
        {
            physical = OpenSession();
            WaitForIdleProbe();
            if (_command is not null || _reader is not null || _reloading) throw ActiveOperation();
            if (_closing is not null) throw new InvalidOperationException("Kingbase connection cleanup is still active.");
            if (_transaction is not null || physical.Queries.TransactionStatus != PgTransactionStatus.Idle)
                throw new InvalidOperationException("The type catalog can only be reloaded while no transaction is active.");
            _reloading = true;
            generation = _generation;
        }
        try
        {
            await physical.ReloadTypesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A failed catalog load leaves the protocol state unknown, so retire the session before releasing the gate.
            try { RetireIfBroken(physical); } catch { }
            lock (_sync) _reloading = false;
            throw;
        }
        lock (_sync)
        {
            _reloading = false;
            if (!ReferenceEquals(_session, physical) || _generation != generation)
                throw new InvalidOperationException("The Kingbase connection changed while its type catalog was reloading.");
        }
    }
    public new KingbaseTransaction BeginTransaction() => (KingbaseTransaction)BeginDbTransaction(IsolationLevel.Unspecified);
    public new KingbaseTransaction BeginTransaction(IsolationLevel isolationLevel) => (KingbaseTransaction)BeginDbTransaction(isolationLevel);
    /// <summary>Begins a local transaction with an explicit transaction-scoped access mode.</summary>
    public KingbaseTransaction BeginTransaction(IsolationLevel isolationLevel, bool readOnly) =>
        BeginLocalTransactionAsync(isolationLevel, CancellationToken.None, readOnly).GetAwaiter().GetResult();
#if !NETSTANDARD2_0
    public ValueTask<KingbaseTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, bool readOnly, CancellationToken cancellationToken = default) =>
        new(BeginLocalTransactionAsync(isolationLevel, cancellationToken, readOnly));
    protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken) =>
        await BeginLocalTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
    public new ValueTask<KingbaseTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
        new(BeginLocalTransactionAsync(IsolationLevel.Unspecified, cancellationToken));
    public new ValueTask<KingbaseTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken = default) =>
        new(BeginLocalTransactionAsync(isolationLevel, cancellationToken));
#else
    public Task<KingbaseTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, bool readOnly, CancellationToken cancellationToken = default) =>
        BeginLocalTransactionAsync(isolationLevel, cancellationToken, readOnly);
    public Task<KingbaseTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
        BeginLocalTransactionAsync(IsolationLevel.Unspecified, cancellationToken);
    public Task<KingbaseTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken = default) =>
        BeginLocalTransactionAsync(isolationLevel, cancellationToken);
#endif
    async Task<KingbaseTransaction> BeginLocalTransactionAsync(IsolationLevel isolationLevel, CancellationToken token, bool? readOnly = null)
    {
        token.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(typeof(IsolationLevel), isolationLevel)) throw new ArgumentOutOfRangeException(nameof(isolationLevel));
        if (IsMySqlConnection) return await BeginMySqlTransactionAsync(isolationLevel, token, readOnly).ConfigureAwait(false);
        if (isolationLevel == IsolationLevel.Unspecified) isolationLevel = IsolationLevel.ReadCommitted;
        var isolation = isolationLevel switch
        {
            IsolationLevel.ReadCommitted => "READ COMMITTED",
            IsolationLevel.RepeatableRead => "REPEATABLE READ",
            IsolationLevel.Serializable => "SERIALIZABLE",
            _ => throw new NotSupportedException("The requested isolation level has no exact supported Kingbase PG mapping.")
        };
        var transaction = new KingbaseTransaction(this, isolationLevel);
        var sql = "BEGIN ISOLATION LEVEL " + isolation + (readOnly switch { true => ", READ ONLY", false => ", READ WRITE", _ => "" });
        using var command = new KingbaseCommand(sql, this, transaction, KingbaseTransactionOperation.Begin);
        try { await command.ExecuteNonQueryAsync(token).ConfigureAwait(false); }
        catch
        {
            try { await transaction.CleanupAsync().ConfigureAwait(false); } catch { }
            throw;
        }
        transaction.Start(isolation, readOnly == true);
        return transaction;
    }
    async Task<KingbaseTransaction> BeginMySqlTransactionAsync(IsolationLevel isolationLevel, CancellationToken token, bool? readOnly)
    {
        if (isolationLevel == IsolationLevel.Unspecified) isolationLevel = IsolationLevel.ReadCommitted;
        var isolation = isolationLevel switch
        {
            IsolationLevel.ReadCommitted => "READ COMMITTED",
            IsolationLevel.RepeatableRead => "REPEATABLE READ",
            IsolationLevel.Serializable => "SERIALIZABLE",
            _ => throw new NotSupportedException("The requested isolation level has no exact supported MySQL mapping.")
        };
        var transaction = new KingbaseTransaction(this, isolationLevel) { SavepointNameByteLimit = 64 };
        try
        {
            using (var set = new KingbaseCommand("SET TRANSACTION ISOLATION LEVEL " + isolation, this))
                await set.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            var start = "START TRANSACTION" + (readOnly switch { true => " READ ONLY", false => " READ WRITE", _ => "" });
            using (var begin = new KingbaseCommand(start, this, transaction, KingbaseTransactionOperation.Begin))
                await begin.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            transaction.Start(isolation, readOnly == true);
            return transaction;
        }
        catch
        {
            try { await transaction.CleanupAsync().ConfigureAwait(false); } catch { }
            throw;
        }
    }
    internal bool OwnsTransaction(KingbaseTransaction transaction) { lock (_sync) return ReferenceEquals(_transaction, transaction); }
    internal void CloseTransaction(KingbaseTransaction transaction) => CloseCore(disposing: false, expectedTransaction: transaction);
    protected override DbCommand CreateDbCommand() { lock (_sync) { ThrowIfDisposed(); return new KingbaseCommand("", this); } }
    public new KingbaseCommand CreateCommand() => (KingbaseCommand)CreateDbCommand();
#if NET6_0_OR_GREATER
    public override bool CanCreateBatch => true;
    protected override DbBatch CreateDbBatch() { lock (_sync) { ThrowIfDisposed(); return new KingbaseBatch(this); } }
    public new KingbaseBatch CreateBatch() => (KingbaseBatch)CreateDbBatch();
#else
    public bool CanCreateBatch => true;
    public KingbaseBatch CreateBatch() { lock (_sync) { ThrowIfDisposed(); return new KingbaseBatch(this); } }
#endif

    internal bool OwnsPreparedStatement(PgQuerySession owner, long generation)
    {
        lock (_sync) return _state == ConnectionState.Open && _generation == generation &&
            _session is not null && ReferenceEquals(_session.Queries, owner);
    }

    internal (PgPhysicalSession Session, long Generation) BeginExecution(KingbaseCommand command, CancellationTokenSource operationCancel,
        KingbaseTransaction? transaction = null, KingbaseTransactionOperation operation = KingbaseTransactionOperation.None)
    {
        lock (_sync)
        {
            while (_idleProbe is not null && ReferenceEquals(_command, _idleProbe))
            {
                Monitor.Wait(_sync);
                operationCancel.Token.ThrowIfCancellationRequested();
            }
            var physical = OpenSession();
            if (_command is not null || _reader is not null || _reloading) throw ActiveOperation();
            if (operation == KingbaseTransactionOperation.Begin)
            {
                if (_transaction is not null || physical.Queries.TransactionStatus != PgTransactionStatus.Idle)
                    throw new InvalidOperationException("A transaction is already active on this Kingbase connection.");
                _transaction = transaction;
                InvalidateLargeObjects();
            }
            else if ((transaction is not null && !ReferenceEquals(transaction, _transaction)) ||
                (operation != KingbaseTransactionOperation.None && transaction is null))
                throw new InvalidOperationException("The command transaction is not the active transaction on this connection.");
            physical.Queries.ResetCommandOutcome();
            _command = command;
            _operationCancel = operationCancel;
            _callbackFailure = null;
            var generation = _generation;
            physical.Queries.NotificationHandler = notification => DispatchNotification(physical, generation, notification);
            physical.Queries.NoticeHandler = notice => DispatchNotice(physical, generation, notice);
            return (physical, _generation);
        }
    }
    internal void ObserveTransaction(KingbaseCommand command, PgPhysicalSession session, long generation,
        KingbaseTransactionOperation operation, bool completed, PgTransactionStatus status, bool endsTransaction, string? savepointName = null, bool rawRollback = false, bool rawScopeControl = false)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_session, session) || _generation != generation || !ReferenceEquals(_command, command))
            {
                if (completed && operation is KingbaseTransactionOperation.Commit or KingbaseTransactionOperation.Rollback) return;
                throw new InvalidOperationException("The Kingbase command no longer owns its connection.");
            }
            if (status == PgTransactionStatus.Idle || (completed && endsTransaction)) { _transaction = null; InvalidateLargeObjects(); }
            else if (completed) ObserveLargeObjectSavepoint(operation, savepointName, rawRollback, rawScopeControl);
            if (operation == KingbaseTransactionOperation.Begin && !completed)
            {
                _transaction = null;
                if (status != PgTransactionStatus.Idle) session.Dispose();
            }
        }
    }
    internal void ObserveReaderTransaction(KingbaseCommand command, PgPhysicalSession session, long generation,
        bool completed, PgTransactionStatus status, bool endsTransaction, bool rawRollback, bool rawScopeControl)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_session, session) || _generation != generation || !ReferenceEquals(_command, command)) return;
            ObserveTransaction(command, session, generation, KingbaseTransactionOperation.None, completed, status,
                endsTransaction, rawRollback: rawRollback, rawScopeControl: rawScopeControl);
        }
    }
    internal void PublishReader(KingbaseCommand command, PgPhysicalSession session, long generation, KingbaseDataReader reader, bool keepExecuting = false)
    {
        lock (_sync)
        {
            if (_state != ConnectionState.Open || !ReferenceEquals(_session, session) || _generation != generation || !ReferenceEquals(_command, command))
                throw new InvalidOperationException("The Kingbase command no longer owns its connection.");
            _reader = reader;
            if (keepExecuting) return;
            _command = null;
            _operationCancel = null;
            session.Queries.NotificationHandler = null;
            session.Queries.NoticeHandler = null;
            _callbackFailure = null;
        }
    }
    internal void ValidateReaderOwner(KingbaseCommand command, PgPhysicalSession session, long generation, KingbaseDataReader? reader)
    {
        if (!OwnsReaderExecution(command, session, generation, reader))
            throw new InvalidOperationException("The Kingbase reader no longer owns its connection.");
    }
    internal bool OwnsReaderExecution(KingbaseCommand command, PgPhysicalSession session, long generation, KingbaseDataReader? reader)
    {
        lock (_sync)
            return _state == ConnectionState.Open && ReferenceEquals(_session, session) && _generation == generation &&
                (reader is null ? ReferenceEquals(_command, command) : ReferenceEquals(_reader, reader));
    }
    internal void SuppressReaderCallbacks(KingbaseCommand command, PgPhysicalSession session, long generation)
    {
        lock (_sync)
            if (ReferenceEquals(_session, session) && _generation == generation && ReferenceEquals(_command, command) && session.IsUsable)
            { session.Queries.NotificationHandler = null; session.Queries.NoticeHandler = null; }
    }
    internal void EndExecution(KingbaseCommand command, PgPhysicalSession session, long generation)
    {
        lock (_sync)
            if (ReferenceEquals(_session, session) && _generation == generation && ReferenceEquals(_command, command))
            {
                _command = null;
                _operationCancel = null;
                if (session.IsUsable) { session.Queries.NotificationHandler = null; session.Queries.NoticeHandler = null; }
                _callbackFailure = null;
            }
    }
    internal void AbortExecution(KingbaseCommand command, PgPhysicalSession session, long generation)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_session, session) || _generation != generation || !ReferenceEquals(_command, command)) return;
            try { session.Dispose(); } catch { }
        }
        RetireIfBroken(session);
    }
    internal void ReleaseReader(KingbaseDataReader reader, PgPhysicalSession session, long generation, bool closeConnection)
    {
        if (closeConnection)
        {
            CloseCore(disposing: false, expectedReader: reader, expectedSession: session, expectedGeneration: generation);
            return;
        }
        lock (_sync)
        {
            if (!ReferenceEquals(_session, session) || _generation != generation || !ReferenceEquals(_reader, reader)) return;
            _reader = null;
        }
    }
    internal void RetireIfBroken(PgPhysicalSession session)
    {
        ConnectionState previous;
        PgSessionPool.Lease? lease;
        lock (_sync)
        {
            if (!ReferenceEquals(_session, session) || session.IsUsable) return;
            previous = _state;
            _state = ConnectionState.Broken;
            _session = null;
            lease = _lease; _lease = null;
            _transaction = null;
            _command = null;
            InvalidateLargeObjects();
            _operationCancel = null;
            _idleProbe = null;
            Monitor.PulseAll(_sync);
        }
        try { if (lease is not null) lease.ReturnAsync(canReset: false).GetAwaiter().GetResult(); else session.Dispose(); }
        finally { Notify(previous, ConnectionState.Broken); KingbaseConnectorEventSource.Log.ConnectionBroken(_id); }
    }
    PgPhysicalSession OpenSession()
    {
        ThrowIfDisposed();
        if (_state != ConnectionState.Open || _session is null) throw new InvalidOperationException("The Kingbase connection is not open.");
        return _session;
    }
    void ThrowIfDisposed() { if (_disposed) throw new ObjectDisposedException(nameof(KingbaseConnection)); }
    static InvalidOperationException ActiveOperation() => new("A Kingbase command or Reader already owns this connection.");
    void Notify(ConnectionState previous, ConnectionState current) { if (previous != current) OnStateChange(new StateChangeEventArgs(previous, current)); }
    protected override void Dispose(bool disposing) { try { if (disposing) CloseCore(disposing: true); } finally { base.Dispose(disposing); } }
#if !NETSTANDARD2_0
    public override Task CloseAsync() => CloseCoreAsync(disposing: false);
    public override ValueTask DisposeAsync() => new(CloseCoreAsync(disposing: true));
#else
    public Task CloseAsync() => CloseCoreAsync(disposing: false);
    public Task DisposeAsync() => CloseCoreAsync(disposing: true);
#endif
}
